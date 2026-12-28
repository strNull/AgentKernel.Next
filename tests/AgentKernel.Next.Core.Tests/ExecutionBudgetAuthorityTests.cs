using System.Security.Cryptography;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class ExecutionBudgetAuthorityTests
{
    [Fact]
    public async Task LegacyOptOutDoesNotReadHostAuthorization()
    {
        Fixture f = await Fixture.CreateAsync();
        AgentExecutionStartRequest legacy = f.Request with { RunRequest = f.Request.RunRequest with { Options = null } };
        Assert.Null(await f.Authority.BindStartAsync(f.Current, legacy, f.Plan, "legacy", default));
        await f.Authority.VerifyOperationAsync(f.Current, "legacy", default);
        Assert.Equal(0, f.Source.Reads);
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task InitialBindingIsReadOnlyAndExactSourceControlsAreSealed()
    {
        Fixture f = await Fixture.CreateAsync();
        ExecutionBudgetBinding binding = Assert.IsType<ExecutionBudgetBinding>(await f.BindingAsync());
        Assert.Equal(f.Request.StartRequestId, binding.RealControl.SourceRequestId);
        Assert.Equal(f.Plan.RunId, binding.RealControl.SourceRunId);
        Assert.Equal("control-v1", binding.RealControl.ControlRevision);
        Assert.Equal(f.Runtime, binding.Environment.Runtime);
        Assert.Equal(1, (await f.Store.GetAsync(f.Current.Scope, "execution"))!.Record.Version);
        Assert.Null((await f.Store.GetAsync(f.Current.Scope, "execution"))!.IterationBudget);
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task RealControlHashIncludesPolymorphicTextContent()
    {
        Fixture f = await Fixture.CreateAsync();
        ExecutionBudgetBinding first = (await f.BindingAsync())!;
        AgentExecutionStartRequest changed = f.Request with { RunRequest = f.Request.RunRequest with
        { UserMessage = f.Request.RunRequest.UserMessage with { Parts = [new TextMessagePart("different real control")] } } };
        ExecutionBudgetBinding second = (await f.Authority.BindStartAsync(f.Current, changed, f.Plan, "different", default))!;
        Assert.NotEqual(first.RealControl.ControlChainIdentity, second.RealControl.ControlChainIdentity);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("execution")]
    [InlineData("start")]
    [InlineData("policy")]
    [InlineData("authorization")]
    [InlineData("paused")]
    [InlineData("termination")]
    [InlineData("model")]
    [InlineData("runtime")]
    [InlineData("missing")]
    public async Task WrongOrUnavailableHostAuthorityCannotEnroll(string change)
    {
        Fixture f = await Fixture.CreateAsync();
        f.Source.Change = source => change switch
        {
            "scope" => source with { Scope = new("foreign", "agent") },
            "execution" => source with { AgentExecutionId = "foreign" },
            "start" => source with { StartRequestId = "foreign" },
            "policy" => source with { PolicyFingerprint = "foreign" },
            "authorization" => source with { AuthorizationRevision = "different" },
            "paused" => source with { Disposition = ExecutionContinuationAuthorizationDisposition.NeedHumanInput },
            "termination" => source with { Disposition = ExecutionContinuationAuthorizationDisposition.Revoked },
            "model" => source with { ModelConfigurationRevision = "different" },
            "runtime" => source with { RuntimeIdentity = "different" },
            "missing" => null,
            _ => throw new InvalidOperationException()
        };
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => f.BindingAsync());
        Assert.Null((await f.Store.GetAsync(f.Current.Scope, "execution"))!.IterationBudget);
        Assert.Equal(0, f.Model.Calls);
    }

    [Theory]
    [InlineData(ExecutionContinuationAuthorizationDisposition.NeedHumanInput)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Revoked)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Unavailable)]
    [InlineData(ExecutionContinuationAuthorizationDisposition.Conflict)]
    public async Task ValidHostRefusalPreservesTypedDisposition(ExecutionContinuationAuthorizationDisposition disposition)
    {
        Fixture f = await Fixture.CreateAsync();
        f.Source.Change = source => source with { Disposition = disposition };
        ExecutionBudgetAuthorizationException exception = await Assert.ThrowsAsync<ExecutionBudgetAuthorizationException>(() => f.BindingAsync());
        Assert.Equal(disposition, exception.Disposition);
        Assert.Null((await f.Store.GetAsync(f.Current.Scope, "execution"))!.IterationBudget);
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task ForeignRefusalCannotClaimAValidatedTypedDisposition()
    {
        Fixture f = await Fixture.CreateAsync();
        f.Source.Change = source => source with
        {
            Scope = new("foreign", "agent"),
            Disposition = ExecutionContinuationAuthorizationDisposition.NeedHumanInput
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.BindingAsync());
    }

    [Fact]
    public async Task ActualCapabilityChangeDuringHostReadIsRejected()
    {
        Fixture f = await Fixture.CreateAsync();
        f.Source.Change = source => { f.Model.Capabilities = f.Model.Capabilities with { ModelName = "changed" }; return source; };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.BindingAsync());
        Assert.False(f.Authority.MatchesDriverBinding(f.Runtime, f.Readiness));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeserializedReceiptContentMatchesWithoutSharingNestedAuthorityLists(bool tampered)
    {
        Fixture f = await Fixture.CreateAsync();
        await f.BindAsync();
        AgentExecutionReferences references = new([f.Plan.RunId], "checkpoint", ["job"], [], [], [], true);
        RunExitReceipt receipt = new("exit", "execution", f.Plan.AdmissionId, 3, f.Plan.ActivationId,
            f.Plan.RunId, "entry", 9, 10, ExecutionExitClassification.Returned,
            new("checkpoint", "digest", "schema", f.Plan.RunId, f.Plan.ActivationId, "thread"),
            new(references, []), null, DateTimeOffset.UtcNow);
        AgentExecutionSnapshot serialized = f.Current with
        {
            Record = f.Current.Record with { Version = 10, LifecycleState = AgentExecutionLifecycleState.Active },
            References = references,
            AcceptedExitReceipt = receipt,
            ExitReceipts = [receipt]
        };
        AgentExecutionSnapshot reopened = JsonSerializer.Deserialize<AgentExecutionSnapshot>(JsonSerializer.Serialize(serialized))!;
        Assert.NotSame(reopened.AcceptedExitReceipt!.AuthoritySeal.References.RunIds,
            reopened.ExitReceipts[0].AuthoritySeal.References.RunIds);
        if (tampered)
            reopened = reopened with { AcceptedExitReceipt = reopened.AcceptedExitReceipt with
            { AuthoritySeal = reopened.AcceptedExitReceipt.AuthoritySeal with { BlockingReferenceIds = ["changed"] } } };
        AgentExecutionContinuationRequest request = new(f.Current.Scope, "execution", "manual", 10, "exit",
            ExecutionContinuationIntent.NormalResume, f.Request.Agent,
            f.Request.RunRequest with { UserMessage = MultimodalMessageFactory.Text(MessageRole.User, "genuine continuation") });
        ExecutionContinuationPlan plan = new("manual-admission", "manual-activation", "manual-run") { ActivationPayloadIdentity = "identity" };
        if (tampered)
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Authority.BindContinuationAsync(reopened, request, plan, "fp", default));
        else
        {
            ExecutionBudgetBinding binding = Assert.IsType<ExecutionBudgetBinding>(
                await f.Authority.BindContinuationAsync(reopened, request, plan, "fp", default));
            Assert.Equal("manual", binding.RealControl.SourceRequestId);
            Assert.Equal("manual-run", binding.RealControl.SourceRunId);
        }
        Assert.Equal(0, f.Model.Calls);
    }

    [Fact]
    public async Task WrongOrUnverifiedStorageCannotEnroll()
    {
        Fixture f = await Fixture.CreateAsync();
        foreach (ExecutionBudgetStorageReadiness readiness in new[]
        {
            f.Readiness with { StorageIdentity = "different-store" },
            f.Readiness with { Kind = ExecutionBudgetWriterReadinessKind.Unverified },
            f.Readiness with { DeploymentEpoch = "" }
        })
        {
            ExecutionBudgetAuthority authority = f.CreateAuthority(readiness);
            Assert.False(authority.MatchesDriverBinding(f.Runtime, readiness));
            await Assert.ThrowsAsync<InvalidOperationException>(() => authority.BindStartAsync(f.Current, f.Request, f.Plan, "fp", default));
        }
        Assert.Equal(0, f.Source.Reads);
    }

    [Theory]
    [InlineData("goal")]
    [InlineData("control")]
    [InlineData("permission")]
    [InlineData("environment")]
    public async Task BoundOperationRechecksImmutableAndRealControlRevisions(string change)
    {
        Fixture f = await Fixture.CreateAsync();
        await f.BindAsync();
        await f.Authority.VerifyOperationAsync(f.Current, "start", default);
        f.Source.Change = source => change switch
        {
            "goal" => source with { GoalRevision = "changed" },
            "control" => source with { ControlRevision = "changed" },
            "permission" => source with { BasePermissionPolicyRevision = "changed" },
            "environment" => source with { EnvironmentRevision = "changed" },
            _ => throw new InvalidOperationException()
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Authority.VerifyOperationAsync(f.Current, "start", default));
        Assert.Equal(2, (await f.Store.GetAsync(f.Current.Scope, "execution"))!.Record.Version);
        Assert.Equal(0, f.Model.Calls);
    }

    private sealed class Fixture
    {
        internal InMemoryAgentExecutionStore Store { get; } = new();
        internal Model Model { get; } = new();
        internal Source Source { get; } = new();
        internal AgentExecutionSnapshot Current { get; private set; } = null!;
        internal AgentExecutionStartRequest Request { get; private set; } = null!;
        internal ExecutionContinuationPlan Plan { get; private set; } = null!;
        internal ExecutionBudgetRuntimeBinding Runtime { get; private set; } = null!;
        internal ExecutionBudgetStorageReadiness Readiness { get; private set; } = null!;
        internal ExecutionBudgetAuthority Authority { get; private set; } = null!;

        internal static async Task<Fixture> CreateAsync()
        {
            Fixture f = new();
            AgentExecutionScope scope = new("session", "agent");
            f.Current = (await f.Store.CreateAsync(new(scope, "execution", "goal-anchor", "thread"))).Snapshot!;
            AgentProfile agent = AgentProfile.CreateBasic("agent", "Agent", "System", new(MaxToolIterations: 8));
            f.Request = new(scope, "execution", "start", 1, agent, new("session",
                MultimodalMessageFactory.Text(MessageRole.User, "real goal"), "thread",
                Options: new() { GoalContinuity = new(), ExecutionIterationBudget = new(24, "authorization", "v1") }));
            f.Plan = new("admission", "activation", "run")
            { ActivationPayloadIdentity = AgentExecutionActivationPayloadIdentity.ForRun(agent,
                f.Request.RunRequest with { Options = f.Request.RunRequest.Options! with { RunId = "run" } }) };
            f.Runtime = new("test", "model", ExecutionIterationBudgetRules.ModelCapabilityIdentity(f.Model.Capabilities), "model-v1", "runtime-v1");
            f.Readiness = new(f.Store.BudgetStoreDescriptor.StorageIdentity, "epoch", "isolated-test", ExecutionBudgetWriterReadinessKind.IsolatedNewStore);
            f.Authority = f.CreateAuthority(f.Readiness);
            return f;
        }

        internal ExecutionBudgetAuthority CreateAuthority(ExecutionBudgetStorageReadiness readiness) =>
            new(Store, new InMemoryAgentRunJobStore(), new InMemoryToolExecutionStateStore(), new Goals(), Source, Model, Runtime, readiness);
        internal Task<ExecutionBudgetBinding?> BindingAsync() => Authority.BindStartAsync(Current, Request, Plan, "fp", default);

        internal async Task BindAsync()
        {
            ExecutionContinuationPayload payload = new(Request.StartRequestId,
                new(Request.StartRequestId, AgentRunJobKind.Run, Request.Agent, Request.RunRequest));
            using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new
            { Request.Scope, Request.AgentExecutionId, Request.StartRequestId, Request.ExpectedExecutionVersion, Payload = payload }));
            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream)) AgentExecutionContinuationCoordinator.WriteCanonical(writer, doc.RootElement);
            string fingerprint = Convert.ToHexString(SHA256.HashData(stream.ToArray()));
            ExecutionBudgetBinding binding = (await Authority.BindStartAsync(Current, Request, Plan, fingerprint, default))!;
            ExecutionStartWriteResult result = await Store.TryBindStartAsync(new("start", Request.Scope, "execution", 1,
                fingerprint, ExecutionIterationBudgetRules.StartSchema, Plan, payload.Payload) { BudgetBinding = binding });
            Assert.Equal(ExecutionStartWriteOutcome.Bound, result.Outcome);
            Current = result.Snapshot!;
        }
    }

    private sealed class Source : IExecutionContinuationAuthorizationProvider
    {
        internal int Reads { get; private set; }
        internal Func<ExecutionContinuationAuthorizationSnapshot, ExecutionContinuationAuthorizationSnapshot?>? Change { get; set; }
        public Task<ExecutionContinuationAuthorizationSnapshot?> GetAuthorizationAsync(ExecutionContinuationAuthorizationRequest request,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            ExecutionContinuationAuthorizationSnapshot snapshot = new(request.Scope, request.AgentExecutionId,
                request.StartRequestId, request.Policy.AuthorizationSourceRef, request.Policy.AuthorizationRevision,
                request.PolicyFingerprint, ExecutionContinuationAuthorizationDisposition.Allowed, "goal", "goal-v1",
                "control", "control-v1", "permission-v1", "environment-v1", "model-v1", "runtime-v1");
            return Task.FromResult(Change is null ? snapshot : Change(snapshot));
        }
    }

    private sealed class Goals : IGoalContinuityContextProvider
    {
        public Task<GoalContinuityContext?> GetContextAsync(GoalContinuityContextRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Prebinding must not invoke the runtime goal provider with an undurable proof.");
    }

    private sealed class Model : IModelClient, IModelClientCapabilityProvider
    {
        public ModelClientCapabilities Capabilities { get; set; } = new("test", "model");
        internal int Calls { get; private set; }
        public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request, CancellationToken cancellationToken = default)
        { Calls++; throw new InvalidOperationException("Read-only authorization must not invoke the model."); }
    }
}
