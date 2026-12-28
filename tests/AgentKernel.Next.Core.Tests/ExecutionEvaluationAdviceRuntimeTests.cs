using System.Collections.Concurrent;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

/// <summary>Exercises the normal verification driver and query against a real isolated durable store.
/// Only the dedicated single-send model boundary is replaced; all execution gates remain live.</summary>
public sealed partial class ExecutionEvaluationAdviceRuntimeTests
{
    [Fact]
    public async Task RegistrationWithoutStartOptIn_LeavesExistingVerificationPathUnchanged()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await VerificationFeedbackFixture.CreateAsync(
            configureKernel: builder => builder.WithExecutionEvaluationAdvice(advice.Inputs, advice.Authorization,
                new SingleSubmissionModelTransport()).WithExecutionEvaluationAdviceModelForTesting(advice.Model));
        advice.Inputs.Host = f.Host;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Null((await f.CurrentAsync()).IterationBudget!.EvaluationAdviceSlot);
        Assert.Equal(0, advice.Inputs.Calls);
        Assert.Equal(0, advice.Authorization.Calls);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task SupportedAdvice_IsQueryable_ButCannotReplaceIndeterminateVerifierOrRunTools()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.BeforeEvaluate = async (request, _) =>
        {
            Assert.Equal(1, advice.Model.Calls);
            ExecutionEvaluationAdviceQueryResult query = await f.Kernel.GetExecutionEvaluationAdviceAsync(
                request, f.Host.GetManifest(request).ManifestIdentity);
            Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Recorded, query.Disposition);
            Assert.Equal(ExecutionEvaluationAdviceConclusion.AppearsSupported, query.Record!.Advice!.Conclusion);
        };

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Null(after.Terminalization);
        Assert.Null(f.Host.Prepared);
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(after).State);
        Assert.Equal(9, ExecutionIterationBudgetRules.ReservedIterationSlots(after.IterationBudget!));
        Assert.Single(await f.JobsAsync());
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(1, advice.Model.Calls);
        Assert.True(advice.Authorization.Calls >= 2);
    }

    [Fact]
    public async Task SatisfiedVerifier_ClosesAndRetainsAdvice_WithoutResamplingAfterReopen()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        string savedSlot = JsonSerializer.Serialize(Slot(await f.CurrentAsync()));
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(savedSlot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, advice.Inputs.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Tool.Calls);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Stale,
            (await QueryAsync(f, advice)).Disposition);
    }

    [Fact]
    public async Task ExistingV3Execution_ReopenedWithoutAdviceProducer_StillClosesFromStoredEvidence()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterManifest = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot pending = await f.CurrentAsync();
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(pending).State);
        Assert.Null(pending.Terminalization);
        Assert.Null(f.Host.Prepared);
        string savedSlot = JsonSerializer.Serialize(Slot(pending));
        ExecutionBudgetRuntimeBinding runtime = f.RuntimeBinding;
        ExecutionBudgetStorageReadiness readiness = f.Readiness;
        int inputs = advice.Inputs.Calls, outboundChecks = advice.Authorization.Calls;

        await f.ReopenWithoutAdditionalConfigurationAsync();

        Assert.Equal(runtime, f.RuntimeBinding);
        Assert.Equal(readiness, f.Readiness);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.NotNull(after.Terminalization);
        Assert.Equal(savedSlot, JsonSerializer.Serialize(Slot(after)));
        Assert.Equal(inputs, advice.Inputs.Calls);
        Assert.Equal(outboundChecks, advice.Authorization.Calls);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(2, f.Host.Evaluations);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task ExistingPreparedV3Outcome_ReopenedWithoutAdviceProducer_RecoversOriginalTerminalRequest()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        ExecutionVerificationPreparedOutcome original = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared);
        AgentExecutionSnapshot pending = await f.CurrentAsync();
        Assert.Null(pending.Terminalization);
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(pending).State);
        string savedSlot = JsonSerializer.Serialize(Slot(pending));
        ExecutionBudgetRuntimeBinding runtime = f.RuntimeBinding;
        ExecutionBudgetStorageReadiness readiness = f.Readiness;
        int inputs = advice.Inputs.Calls, outboundChecks = advice.Authorization.Calls;

        await f.ReopenWithoutAdditionalConfigurationAsync();

        Assert.Equal(runtime, f.RuntimeBinding);
        Assert.Equal(readiness, f.Readiness);
        Assert.Equal(original.Feedback.Manifest.ManifestIdentity, Slot(pending).Context!.ManifestIdentity);
        Assert.Equal(PreparedTerminalizationAuthorizationDisposition.Allowed, f.Host.PreparedAuthorization);
        ExecutionEvaluationAdviceQueryResult ordinaryRead = await QueryAsync(f, advice);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Denied, ordinaryRead.Disposition);
        Assert.Null(ordinaryRead.Record);
        int ordinaryReadsBlockedByPrepared = f.Host.GenericReadsWhilePrepared;
        Assert.True(ordinaryReadsBlockedByPrepared > 0);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(original.Request, after.Terminalization!.Request);
        Assert.Equal(savedSlot, JsonSerializer.Serialize(Slot(after)));
        Assert.Equal(inputs, advice.Inputs.Calls);
        Assert.Equal(outboundChecks, advice.Authorization.Calls);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, f.Host.Confirms);
        Assert.Equal(ordinaryReadsBlockedByPrepared, f.Host.GenericReadsWhilePrepared);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(3, f.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedManifestMismatch_ConflictsUnlessOriginalTerminalReceiptAlreadyCommitted(bool alreadyCommitted)
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterPrepare = !alreadyCommitted;
        f.Host.ThrowAfterConfirm = alreadyCommitted;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        AgentExecutionSnapshot pending = await f.CurrentAsync();
        ExecutionVerificationPreparedOutcome original = Assert.IsType<ExecutionVerificationPreparedOutcome>(f.Host.Prepared);
        Assert.Equal(ExecutionEvaluationAdviceState.Recorded, Slot(pending).State);
        Assert.Equal(original.Feedback.Manifest.ManifestIdentity, Slot(pending).Context!.ManifestIdentity);
        Assert.Equal(alreadyCommitted, pending.Terminalization is not null);
        string savedSlot = JsonSerializer.Serialize(Slot(pending));
        int purposeAuthorizations = f.Host.PreparedAuthorizations;
        f.Host.ReplacePreparedFeedbackForTest(WithDifferentValidManifest);
        Assert.Equal(original.Request, f.Host.Prepared!.Request);
        Assert.Equal(original.Feedback.Request, f.Host.Prepared.Feedback.Request);
        Assert.NotEqual(Slot(pending).Context!.ManifestIdentity, f.Host.Prepared.Feedback.Manifest.ManifestIdentity);
        await f.ReopenWithoutAdditionalConfigurationAsync();

        ExecutionVerificationAdvanceResult result = await f.AdvanceAsync(before);

        Assert.Equal(alreadyCommitted ? ExecutionVerificationAdvanceDisposition.Succeeded
            : ExecutionVerificationAdvanceDisposition.Conflict, result.Disposition);
        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(savedSlot, JsonSerializer.Serialize(Slot(after)));
        Assert.Equal(pending.Record.Version, after.Record.Version);
        Assert.Equal(purposeAuthorizations, f.Host.PreparedAuthorizations);
        if (alreadyCommitted)
        {
            Assert.Equal(original.Request, after.Terminalization!.Request);
            Assert.Equal(JsonSerializer.Serialize(pending.Terminalization), JsonSerializer.Serialize(after.Terminalization));
            Assert.Equal(2, f.Host.Confirms);
        }
        else
        {
            Assert.Null(after.Terminalization);
            Assert.Equal(0, f.Host.Confirms);
        }
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task PreparedPurposeAuthorization_ConcurrentDifferentManifestChargeConflictsWithUnchangedParentVersion()
    {
        AdviceHarness advice = new();
        advice.Inputs.Disposition = EvaluationAdviceInputDisposition.Unavailable;
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        IExecutionEvaluationAdviceStore secondStore = f.OpenAdditionalStore();
        string? chargedManifest = null;
        f.Host.BeforePreparedAuthorization = async (authorization, ct) =>
        {
            Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(await f.CurrentAsync()).State);
            ExecutionVerificationFeedback other = WithDifferentValidManifest(authorization.Outcome.Feedback);
            ExecutionEvaluationAdvicePolicy policy = before.IterationBudget!.Policy.EvaluationAdvicePolicy!;
            EvaluationDispatchContext context = new(other.Request, "pending", other.Manifest.ManifestIdentity,
                "concurrent-purpose-authorization-projection", f.RuntimeBinding, policy);
            context = context with
            {
                EvaluationId = ExecutionEvaluationAdviceRules.EvaluationId(context.Request, context.ManifestIdentity,
                    context.ProjectionDigest, policy, f.RuntimeBinding)
            };
            Assert.Equal(EvaluationAdviceWriteDisposition.Charged,
                await secondStore.TryChargeOnceAsync(context, f.Readiness, ct));
            Assert.Equal(before.Record.Version, (await f.CurrentAsync()).Record.Version);
            chargedManifest = context.ManifestIdentity;
        };

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);

        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.NotNull(chargedManifest);
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Equal(ExecutionEvaluationAdviceState.Charged, Slot(after).State);
        Assert.Equal(chargedManifest, Slot(after).Context!.ManifestIdentity);
        Assert.NotEqual(f.Host.Prepared!.Feedback.Manifest.ManifestIdentity, chargedManifest);
        Assert.Null(after.Terminalization);
        Assert.Equal(1, f.Host.PreparedAuthorizations);
        Assert.Equal(0, f.Host.GenericReadsWhilePrepared);
        Assert.Equal(0, f.Host.Confirms);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Host.Prepares);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task RecordedWinner_IsStillQueryableAfterReopenWithoutAdviceRegistration()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        string winner = JsonSerializer.Serialize(Slot(await f.CurrentAsync()));
        int inputs = advice.Inputs.Calls, outboundChecks = advice.Authorization.Calls;
        await f.ReopenWithoutAdditionalConfigurationAsync();
        string snapshot = JsonSerializer.Serialize(await f.CurrentAsync());

        ExecutionEvaluationAdviceQueryResult query = await QueryAsync(f, advice);

        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Recorded, query.Disposition);
        Assert.Equal(winner, JsonSerializer.Serialize(query.Record));
        Assert.Equal(snapshot, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(inputs, advice.Inputs.Calls);
        Assert.Equal(outboundChecks, advice.Authorization.Calls);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task WithoutAdviceRegistration_RecordedManifestStillRejectsDifferentValidHostManifest()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.ThrowAfterManifest = true;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        string winner = JsonSerializer.Serialize(Slot(await f.CurrentAsync()));
        int inputs = advice.Inputs.Calls, outboundChecks = advice.Authorization.Calls;
        await f.ReopenWithoutAdditionalConfigurationAsync();
        f.Host.TransformFeedback = WithDifferentValidManifest;

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);

        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Equal(winner, JsonSerializer.Serialize(Slot(after)));
        Assert.Null(after.Terminalization);
        Assert.Null(f.Host.Prepared);
        Assert.Equal(inputs, advice.Inputs.Calls);
        Assert.Equal(outboundChecks, advice.Authorization.Calls);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(2, f.Host.Evaluations);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task WithoutAdviceRegistration_ConcurrentChildChargeRejectsDifferentHostManifestDespiteUnchangedParentVersion()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(before).State);
        await f.ReopenWithoutAdditionalConfigurationAsync();
        IExecutionEvaluationAdviceStore secondStore = f.OpenAdditionalStore();
        string? chargedManifest = null;
        f.Host.BeforeEvaluate = async (request, ct) =>
        {
            ExecutionVerificationEvidenceManifest manifest = f.Host.GetManifest(request);
            ExecutionEvaluationAdvicePolicy policy = before.IterationBudget!.Policy.EvaluationAdvicePolicy!;
            EvaluationDispatchContext context = new(request, "pending", manifest.ManifestIdentity,
                "concurrent-authorized-projection", f.RuntimeBinding, policy);
            context = context with
            {
                EvaluationId = ExecutionEvaluationAdviceRules.EvaluationId(request, context.ManifestIdentity,
                    context.ProjectionDigest, policy, f.RuntimeBinding)
            };
            Assert.Equal(EvaluationAdviceWriteDisposition.Charged,
                await secondStore.TryChargeOnceAsync(context, f.Readiness, ct));
            AgentExecutionSnapshot charged = await f.CurrentAsync();
            Assert.Equal(before.Record.Version, charged.Record.Version);
            Assert.Equal(ExecutionEvaluationAdviceState.Charged, Slot(charged).State);
            chargedManifest = manifest.ManifestIdentity;
        };
        f.Host.TransformFeedback = WithDifferentValidManifest;

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);

        AgentExecutionSnapshot after = await f.CurrentAsync();
        Assert.NotNull(chargedManifest);
        Assert.Equal(before.Record.Version, after.Record.Version);
        Assert.Equal(chargedManifest, Slot(after).Context!.ManifestIdentity);
        Assert.Equal(ExecutionEvaluationAdviceState.Charged, Slot(after).State);
        Assert.Null(after.Terminalization);
        Assert.Null(f.Host.Prepared);
        Assert.Equal(0, advice.Inputs.Calls);
        Assert.Equal(0, advice.Authorization.Calls);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Tool.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task SpentLifetimeAdvice_DoesNotBlockDeterministicVerificationAtLaterBoundary()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.NotSatisfied;
        AgentExecutionSnapshot first = await f.StartAsync();
        ExecutionVerificationAdvanceResult continued = await f.AdvanceAsync(first);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.JobSubmitted, continued.Disposition);
        await f.WaitAsync(continued.Job!.JobId);
        AgentExecutionSnapshot second = await f.CurrentAsync();
        string originalSlot = JsonSerializer.Serialize(Slot(second));
        Assert.Equal(17, ExecutionIterationBudgetRules.ReservedIterationSlots(second.IterationBudget!));
        f.Host.Conclusion = ExecutionVerificationConclusion.Satisfied;

        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(second)).Disposition);
        Assert.Equal(originalSlot, JsonSerializer.Serialize(Slot(await f.CurrentAsync())));
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(2, f.Host.Evaluations);
        Assert.Equal(2, (await f.JobsAsync()).Count);
        Assert.Equal(2, f.Tool.Calls);
        Assert.Single((await f.Kernel.ConversationStore.GetMessagesAsync(VerificationFeedbackFixture.ThreadId, 100)), m => m.Role == MessageRole.User);
    }

    [Theory]
    [InlineData(EvaluationAdviceInputDisposition.Unavailable)]
    [InlineData(EvaluationAdviceInputDisposition.AlreadyEvaluated)]
    public async Task OptionalInputUnavailable_StillRunsDeterministicVerifier(EvaluationAdviceInputDisposition disposition)
    {
        AdviceHarness advice = new();
        advice.Inputs.Disposition = disposition;
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(await f.CurrentAsync()).State);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task OutboundDenied_DoesNotSpendSlotOrBlockExistingVerifier()
    {
        AdviceHarness advice = new();
        advice.Authorization.Decide = (_, _) => EvaluationAdviceAuthorizationDisposition.Denied;
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Succeeded, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(await f.CurrentAsync()).State);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task OriginalPermissionRevoked_StopsBeforeInputAdviceAndVerifier()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        Assert.Equal(ExecutionVerificationAdvanceDisposition.AuthorizationDenied, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, advice.Inputs.Calls);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(await f.CurrentAsync()).State);
        Assert.Single(await f.JobsAsync());
    }

    [Theory]
    [InlineData("request")]
    [InlineData("scope")]
    [InlineData("manifest")]
    [InlineData("projection")]
    [InlineData("criteria")]
    public async Task PoisonedFrozenEnvelope_ConflictsBeforeDispatchOrVerifier(string poison)
    {
        AdviceHarness advice = new();
        advice.Inputs.Transform = input => poison switch
        {
            "request" => input with { Request = input.Request with { ExpectedExecutionVersion = input.Request.ExpectedExecutionVersion + 1 } },
            "scope" => input with { Manifest = Reidentify(input.Manifest with { Evidence = [input.Manifest.Evidence[0] with { Scope = new("other-session", "other-agent") }] }) },
            "manifest" => input with { Manifest = input.Manifest with { ManifestIdentity = "untrusted-identity" } },
            "criteria" => ReidentifyProjection(input with { CriteriaContentRef = "other-criteria-content" }),
            _ => input with { ProjectionDigest = "untrusted-projection" }
        };
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(0, f.Host.Evaluations);
        Assert.Equal(0, advice.Authorization.Calls);
        Assert.Equal(ExecutionEvaluationAdviceState.Unused, Slot(await f.CurrentAsync()).State);
        Assert.Null((await f.CurrentAsync()).Terminalization);
    }

    [Fact]
    public async Task DifferentValidAdviceManifest_CannotBorrowSatisfiedVerifierAssessment()
    {
        AdviceHarness advice = new();
        advice.Inputs.Transform = input => input with
        {
            Manifest = Reidentify(input.Manifest with
            {
                Evidence = [input.Manifest.Evidence[0] with { ContentIdentity = "different-stored-content" }]
            })
        };
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Conflict, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, f.Host.Evaluations);
        Assert.Null(f.Host.Prepared);
        Assert.Null((await f.CurrentAsync()).Terminalization);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task HostMutatesItsInputAfterReturn_DispatchedSnapshotRemainsOriginal()
    {
        AdviceHarness advice = new();
        advice.Authorization.Decide = (_, count) =>
        {
            if (count == 1) advice.Inputs.MutableProjection![0] = new(0, "injected replacement after freeze");
            return EvaluationAdviceAuthorizationDisposition.Allowed;
        };
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        FrozenEvaluationInput sent = Assert.IsType<FrozenEvaluationInput>(advice.Model.Input);
        Assert.Equal("Stored authorized observation", Assert.Single(sent.Projection).Content);
        Assert.Equal(sent.ProjectionDigest, ExecutionEvaluationAdviceRules.ProjectionDigest(sent));
        Assert.Equal(sent.ProjectionDigest, Slot(await f.CurrentAsync()).Context!.ProjectionDigest);
        Assert.Equal(1, advice.Model.Calls);
    }

    [Fact]
    public async Task PermissionRevokedAfterCharge_SpendsUnknownWithoutModelOrRepeat()
    {
        AdviceHarness advice = new();
        advice.Authorization.Decide = (_, count) => count == 1
            ? EvaluationAdviceAuthorizationDisposition.Allowed : EvaluationAdviceAuthorizationDisposition.Denied;
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(ExecutionEvaluationAdviceState.Unknown, Slot(await f.CurrentAsync()).State);
        Assert.Equal(0, advice.Model.Calls);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(0, advice.Model.Calls);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task ModelResponseLost_DurableUnknownIsNeverResampledAfterReopen()
    {
        AdviceHarness advice = new();
        advice.Model.Invoke = _ => throw new IOException("simulated lost response");
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(ExecutionEvaluationAdviceState.Unknown, Slot(await f.CurrentAsync()).State);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Single(await f.JobsAsync());
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task OutboundPermissionRevokedDuringModelCall_DoesNotPublishLateAdvice()
    {
        AdviceHarness advice = new();
        advice.Authorization.Decide = (_, count) => count <= 2
            ? EvaluationAdviceAuthorizationDisposition.Allowed : EvaluationAdviceAuthorizationDisposition.Denied;
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        ExecutionEvaluationAdviceRecord slot = Slot(await f.CurrentAsync());
        Assert.Equal(ExecutionEvaluationAdviceState.Unknown, slot.State);
        Assert.Null(slot.Advice);
        Assert.Null(slot.AdviceDigest);
        Assert.False(slot.FromModel);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Equal(1, f.Tool.Calls);
    }

    [Fact]
    public async Task CallerCancellation_AfterCharge_DoesNotFreeSlotOrAllowResubmission()
    {
        AdviceHarness advice = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        advice.Model.Invoke = async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Supported();
        };
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        using CancellationTokenSource cancel = new();
        Task<ExecutionVerificationAdvanceResult> advance = f.Kernel.TryAdvanceVerificationFeedbackAsync(f.Request(before), cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ExecutionEvaluationAdviceState.Charged, Slot(await f.CurrentAsync()).State);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown, (await QueryAsync(f, advice)).Disposition);
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Unknown, (await f.AdvanceAsync(before)).Disposition);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await advance);
        await f.ReopenAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        Assert.Contains(Slot(await f.CurrentAsync()).State,
            new[] { ExecutionEvaluationAdviceState.Charged, ExecutionEvaluationAdviceState.Unknown });
        Assert.Equal(1, advice.Model.Calls);
        Assert.Single(await f.JobsAsync());
    }

    [Fact]
    public async Task Query_IsReadOnly_AndRejectsWrongIdentityOrRevokedAuthority()
    {
        AdviceHarness advice = new();
        await using VerificationFeedbackFixture f = await CreateAsync(advice);
        f.Host.Conclusion = ExecutionVerificationConclusion.Indeterminate;
        AgentExecutionSnapshot before = await f.StartAsync();
        Assert.Equal(ExecutionVerificationAdvanceDisposition.Indeterminate, (await f.AdvanceAsync(before)).Disposition);
        FrozenEvaluationInput input = advice.Inputs.Last!;
        string snapshot = JsonSerializer.Serialize(await f.CurrentAsync());
        int inputs = advice.Inputs.Calls, auth = advice.Authorization.Calls, verifier = f.Host.Evaluations;
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Recorded, (await QueryAsync(f, advice)).Disposition);
        ExecutionEvaluationAdviceQueryResult wrongManifest = await f.Kernel.GetExecutionEvaluationAdviceAsync(input.Request, "wrong-manifest");
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Conflict, wrongManifest.Disposition);
        Assert.Null(wrongManifest.Record);
        ExecutionEvaluationAdviceQueryResult wrongScope = await f.Kernel.GetExecutionEvaluationAdviceAsync(
            input.Request with { Scope = new("other-session", "other-agent") }, input.Manifest.ManifestIdentity);
        Assert.NotEqual(ExecutionEvaluationAdviceQueryDisposition.Recorded, wrongScope.Disposition);
        Assert.Null(wrongScope.Record);
        f.Host.Authorization = ExecutionContinuationAuthorizationDisposition.Revoked;
        ExecutionEvaluationAdviceQueryResult denied = await QueryAsync(f, advice);
        Assert.Equal(ExecutionEvaluationAdviceQueryDisposition.Denied, denied.Disposition);
        Assert.Null(denied.Record);
        Assert.Equal(snapshot, JsonSerializer.Serialize(await f.CurrentAsync()));
        Assert.Equal(inputs, advice.Inputs.Calls);
        Assert.Equal(auth, advice.Authorization.Calls);
        Assert.Equal(verifier, f.Host.Evaluations);
        Assert.Equal(1, advice.Model.Calls);
        Assert.Single(await f.JobsAsync());
    }

    private static async Task<VerificationFeedbackFixture> CreateAsync(AdviceHarness advice)
    {
        VerificationFeedbackFixture fixture = await VerificationFeedbackFixture.CreateAsync(
            configureKernel: builder => builder.WithExecutionEvaluationAdvice(advice.Inputs, advice.Authorization,
                new SingleSubmissionModelTransport()).WithExecutionEvaluationAdviceModelForTesting(advice.Model),
            configureBudget: budget => budget with
            {
                EvaluationAdvicePolicy = new("evidence-advice", "v1", "compare-stored-evidence", "isolated-test", "outbound-grant", "v1")
            });
        advice.Inputs.Host = fixture.Host;
        return fixture;
    }

    private static ExecutionEvaluationAdviceRecord Slot(AgentExecutionSnapshot snapshot) =>
        Assert.IsType<ExecutionEvaluationAdviceRecord>(snapshot.IterationBudget!.EvaluationAdviceSlot);

    private static Task<ExecutionEvaluationAdviceQueryResult> QueryAsync(VerificationFeedbackFixture fixture, AdviceHarness advice) =>
        fixture.Kernel.GetExecutionEvaluationAdviceAsync(advice.Inputs.Last!.Request, advice.Inputs.Last.Manifest.ManifestIdentity);

    private static EvaluationAdviceModelResult Supported() =>
        new(new(ExecutionEvaluationAdviceConclusion.AppearsSupported, [0], []), true);

    private static ExecutionVerificationEvidenceManifest Reidentify(ExecutionVerificationEvidenceManifest manifest) =>
        manifest with { ManifestIdentity = ExecutionVerificationFeedbackRules.ManifestIdentity(manifest) };

    private static FrozenEvaluationInput ReidentifyProjection(FrozenEvaluationInput input) =>
        input with { ProjectionDigest = ExecutionEvaluationAdviceRules.ProjectionDigest(input) };

    private static ExecutionVerificationFeedback WithDifferentValidManifest(ExecutionVerificationFeedback feedback)
    {
        ExecutionVerificationFeedback changed = feedback with
        {
            Manifest = Reidentify(feedback.Manifest with
            {
                Evidence = [feedback.Manifest.Evidence[0] with { ContentIdentity = "another-valid-stored-content" }]
            })
        };
        Assert.True(ExecutionVerificationFeedbackRules.ValidateFeedback(changed));
        Assert.Equal(feedback.Request, changed.Request);
        Assert.NotEqual(feedback.Manifest.ManifestIdentity, changed.Manifest.ManifestIdentity);
        return changed;
    }

    private sealed class AdviceHarness
    {
        internal readonly StoredInputs Inputs = new();
        internal readonly OutboundAuthorization Authorization = new();
        internal readonly AdviceModel Model = new();
    }

    private sealed class StoredInputs : IExecutionEvaluationAdviceInputSource
    {
        internal VerificationFeedbackFixture.StoredHost Host = null!;
        internal EvaluationAdviceInputDisposition Disposition = EvaluationAdviceInputDisposition.Frozen;
        internal Func<FrozenEvaluationInput, FrozenEvaluationInput>? Transform;
        internal EvaluationEvidenceProjection[]? MutableProjection;
        internal FrozenEvaluationInput? Last;
        internal int Calls;
        private readonly ConcurrentDictionary<string, FrozenEvaluationInput> _frozen = new();

        public Task<EvaluationAdviceInputResult> GetFrozenInputAsync(ExecutionVerificationRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            if (Disposition != EvaluationAdviceInputDisposition.Frozen)
                return Task.FromResult(new EvaluationAdviceInputResult(Disposition));
            if (Host.HasEvaluation(request))
                return Task.FromResult(new EvaluationAdviceInputResult(EvaluationAdviceInputDisposition.AlreadyEvaluated));
            Last = _frozen.GetOrAdd(request.VerificationRequestId, _ =>
            {
                MutableProjection = [new(0, "Stored authorized observation")];
                FrozenEvaluationInput input = new(request, Host.GetManifest(request), request.Policy.CriteriaContentIdentity,
                    "The stored observation must satisfy the original criterion.", "projection-ref", "projection-v1", "", MutableProjection);
                return input with { ProjectionDigest = ExecutionEvaluationAdviceRules.ProjectionDigest(input) };
            });
            return Task.FromResult(new EvaluationAdviceInputResult(EvaluationAdviceInputDisposition.Frozen, Transform?.Invoke(Last) ?? Last));
        }
    }

    private sealed class OutboundAuthorization : IExecutionEvaluationAdviceAuthorization
    {
        internal int Calls;
        internal Func<EvaluationDispatchContext, int, EvaluationAdviceAuthorizationDisposition>? Decide;
        public Task<EvaluationAdviceAuthorizationResult> AuthorizeDispatchAsync(EvaluationDispatchContext context, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref Calls);
            return Task.FromResult(new EvaluationAdviceAuthorizationResult(context.ContextIdentity,
                Decide?.Invoke(context, call) ?? EvaluationAdviceAuthorizationDisposition.Allowed));
        }
    }

    private sealed class AdviceModel : IEvaluationAdviceModel
    {
        internal int Calls;
        internal FrozenEvaluationInput? Input;
        internal Func<CancellationToken, Task<EvaluationAdviceModelResult>> Invoke = _ => Task.FromResult(Supported());
        public PreparedEvaluationAdviceCall? Prepare(FrozenEvaluationInput input, ExecutionBudgetRuntimeBinding runtime, string evaluationId)
        {
            Input = input;
            return new(async cancellationToken =>
            {
                Interlocked.Increment(ref Calls);
                return await Invoke(cancellationToken);
            });
        }
    }
}
