using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class VerificationBoundaryProjectionTests
{
    [Fact]
    public void LegacyBindingSerialization_RemainsByteIdentical()
    {
        ExecutionCheckpointBinding binding = new("checkpoint", "digest", "schema", "run", "activation", "thread");
        const string expected = "{\"CheckpointId\":\"checkpoint\",\"CanonicalDigest\":\"digest\",\"Schema\":\"schema\",\"SourceRunId\":\"run\",\"ActivationId\":\"activation\",\"PrimaryThreadId\":\"thread\"}";
        Assert.Equal(expected, JsonSerializer.Serialize(binding));
        Assert.Equal(binding, JsonSerializer.Deserialize<ExecutionCheckpointBinding>(expected));
    }

    [Theory]
    [InlineData(null, WorkflowCheckpointKind.Completed, ExecutionVerificationBoundaryKind.Other)]
    [InlineData("NeedVerification", WorkflowCheckpointKind.Completed, ExecutionVerificationBoundaryKind.Other)]
    [InlineData("NeedApproval", WorkflowCheckpointKind.AwaitingApproval, ExecutionVerificationBoundaryKind.Other)]
    [InlineData("BudgetExhausted", WorkflowCheckpointKind.Completed, ExecutionVerificationBoundaryKind.BudgetExhausted)]
    [InlineData("BudgetExhausted", WorkflowCheckpointKind.AwaitingApproval, null)]
    [InlineData("budgetexhausted", WorkflowCheckpointKind.Completed, null)]
    [InlineData("3", WorkflowCheckpointKind.Completed, null)]
    [InlineData("future-reason", WorkflowCheckpointKind.Completed, null)]
    public void TypedProjection_UsesExactCheckpointProvenance(string? reason, WorkflowCheckpointKind kind,
        ExecutionVerificationBoundaryKind? expected)
    {
        WorkflowCheckpoint checkpoint = new("checkpoint", "thread", "session", "agent", 7, kind,
            DateTimeOffset.UnixEpoch, Metadata: reason is null ? null :
                new Dictionary<string, string> { ["goalContinuityStopReason"] = reason });
        Assert.Equal(expected, AgentExecutionBoundaryCoordinator.ProjectVerificationBoundary(checkpoint, true));
        Assert.Null(AgentExecutionBoundaryCoordinator.ProjectVerificationBoundary(checkpoint, false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RuntimeBinding_SealsTypedCheckpointOnlyForNewPolicy_AndSurvivesReopen(bool enabled, bool exhausted)
    {
        await using VerificationFeedbackFixture fixture = await VerificationFeedbackFixture.CreateAsync(
            budgetExhaustion: exhausted, configureBudget: budget => budget with
            {
                VerificationFeedbackPolicy = budget.VerificationFeedbackPolicy! with
                {
                    BudgetExhaustedVerification = enabled ? ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1 :
                        ExecutionBudgetExhaustedVerificationPolicy.TerminalOnlyV1
                }
            });
        AgentExecutionSnapshot snapshot = await fixture.StartAsync();
        ExecutionCheckpointBinding binding = Assert.IsType<ExecutionCheckpointBinding>(snapshot.AcceptedExitReceipt?.CheckpointBinding);
        ExecutionVerificationBoundaryKind? expected = !enabled ? null : exhausted
            ? ExecutionVerificationBoundaryKind.BudgetExhausted : ExecutionVerificationBoundaryKind.Other;
        Assert.Equal(expected, binding.VerificationBoundary);
        Assert.Equal(binding, snapshot.Admission!.Boundary!.ObservedCheckpoint);
        Assert.Contains(binding, snapshot.Admission.Boundary.CheckpointBindings);
        await fixture.ReopenAsync();
        Assert.Equal(binding, (await fixture.CurrentAsync()).AcceptedExitReceipt!.CheckpointBinding);

        AgentExecutionBoundaryCoordinator coordinator = new(fixture.Store, fixture.Store, fixture.Store,
            fixture.Store, fixture.Store, null, fixture.Store);
        Assert.True(await coordinator.VerifyAcceptedCheckpointAsync(snapshot, CancellationToken.None));
        foreach (ExecutionVerificationBoundaryKind? corrupt in new ExecutionVerificationBoundaryKind?[]
            { null, ExecutionVerificationBoundaryKind.Other, ExecutionVerificationBoundaryKind.BudgetExhausted, (ExecutionVerificationBoundaryKind)999 })
        {
            if (corrupt == expected) continue;
            AgentExecutionSnapshot altered = snapshot with
            {
                AcceptedExitReceipt = snapshot.AcceptedExitReceipt! with
                {
                    CheckpointBinding = binding with { VerificationBoundary = corrupt }
                }
            };
            Assert.False(await coordinator.VerifyAcceptedCheckpointAsync(altered, CancellationToken.None));
        }
    }
}
