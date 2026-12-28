using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>One bounded transition, using the original admission and delivery authorities.</summary>
internal sealed class ExecutionBudgetCoordinator(IAgentExecutionIterationBudgetStore store,
    AgentExecutionContinuationCoordinator continuation, AgentExecutionBoundaryCoordinator boundary,
    IAgentRunJobStore jobs, IApprovalStore approvals, IToolExecutionStateStore tools)
{
    internal async Task<ExecutionBudgetAdvanceResult> AdvanceAsync(ExecutionBudgetAdvanceRequest request,
        CancellationToken cancellationToken)
    {
        AgentExecutionStoreRules.ValidateScope(request.Scope);
        if (string.IsNullOrWhiteSpace(request.AgentExecutionId) || request.ExpectedExecutionVersion < 1 ||
            string.IsNullOrWhiteSpace(request.PredecessorExitReceiptId))
            throw new ArgumentException("An exact execution boundary is required.", nameof(request));
        try
        {
            AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (current is null || !ExecutionIterationBudgetRules.ValidateSnapshot(current))
                return Result(ExecutionBudgetAdvanceDisposition.Unknown, "budget.execution_unavailable");
            if (current.IterationBudget is not { } budget)
                return Result(ExecutionBudgetAdvanceDisposition.NotOptedIn, "budget.not_enrolled");
            string requestId = ExecutionIterationBudgetRules.CreateSegmentRequestId(request.Scope,
                request.AgentExecutionId, budget.PolicyFingerprint, request.PredecessorExitReceiptId);
            ExecutionContinuationRecord? existing = current.Continuations.SingleOrDefault(x => x.RequestId == requestId);
            AgentExecutionContinuationRequest operation;
            if (existing is not null)
            {
                // Exact retry uses its durable source/version, never a new plan or a replenished allowance.
                if (existing.Intent != ExecutionContinuationIntent.BudgetSegment ||
                    existing.ExpectedExecutionVersion != request.ExpectedExecutionVersion ||
                    !AgentExecutionContinuationCoordinator.PayloadIsValid(current, existing))
                    return Result(ExecutionBudgetAdvanceDisposition.Conflict, "budget.request_conflict");
                AgentRunJobPayload source = current.ContinuationPayloads.Single(x => x.RequestId == requestId).Payload;
                operation = new(request.Scope, request.AgentExecutionId, requestId, existing.ExpectedExecutionVersion,
                    existing.PredecessorExitReceiptId, existing.Intent, source.Agent, source.RunRequest);
            }
            else
            {
                if (current.Record.Version != request.ExpectedExecutionVersion ||
                    current.AcceptedExitReceipt?.ExitReceiptId != request.PredecessorExitReceiptId)
                    return Result(ExecutionBudgetAdvanceDisposition.Conflict, "budget.boundary_conflict");
                if (current.Record.LifecycleState == AgentExecutionLifecycleState.NeedsReconciliation)
                    return Result(ExecutionBudgetAdvanceDisposition.NeedReconciliation, "budget.reconciliation_required");
                if (budget.Policy.VerificationFeedbackPolicy?.BudgetExhaustedVerification?.Schema ==
                    ExecutionBudgetExhaustedVerificationPolicy.VerifyThenContinueV1.Schema)
                {
                    if (current.AcceptedExitReceipt is { Classification: ExecutionExitClassification.Returned } accepted &&
                        (accepted.CheckpointBinding?.VerificationBoundary is not { } kind || !Enum.IsDefined(kind)))
                        return Result(ExecutionBudgetAdvanceDisposition.Unknown, "budget.verification_boundary_unavailable");
                    // Opt-in executions always route automatic successors through verification.
                    // A mutable Job result tag cannot turn an Other checkpoint into raw budget authority.
                    return Result(ExecutionBudgetAdvanceDisposition.IneligibleBoundary, "budget.verification_required");
                }
                if ((long)ExecutionIterationBudgetRules.ReservedIterationSlots(budget) + budget.RunIterationLimit > budget.Policy.MaxTotalIterationSlots)
                    return Result(ExecutionBudgetAdvanceDisposition.BudgetLimitReached, "budget.limit_reached");
                if (!await continuation.IsBudgetBoundaryAsync(current, cancellationToken) ||
                    !await boundary.VerifyAcceptedCheckpointAsync(current, cancellationToken))
                    return Result(ExecutionBudgetAdvanceDisposition.IneligibleBoundary, "budget.boundary_ineligible");
                ExecutionBoundaryAuthorityInspection observed = await new ExecutionBoundaryAuthorityReader(jobs, approvals, tools)
                    .InspectAsync(current, current.References, null, false, cancellationToken);
                if (!observed.IsSafe)
                    return Result(observed.PendingApprovals.Count > 0 ? ExecutionBudgetAdvanceDisposition.NeedApproval :
                        ExecutionBudgetAdvanceDisposition.NeedReconciliation, "budget.authority_unsettled");
                IReadOnlyList<ToolExecutionState> states = await tools.QueryToolExecutionStatesAsync(
                    new(request.Scope.SessionId, current.Record.PrimaryThreadId, request.Scope.AgentId, Take: 1000), cancellationToken);
                if (states.Count >= 1000 || states.Select(x => x.ExecutionId).Distinct(StringComparer.Ordinal).Count() != states.Count ||
                    states.Any(x => x.Preparation.SessionId != request.Scope.SessionId ||
                        x.Preparation.ThreadId != current.Record.PrimaryThreadId || x.Preparation.AgentId != request.Scope.AgentId))
                    return Result(ExecutionBudgetAdvanceDisposition.Unknown, "budget.observations_incomplete");
                IReadOnlyList<string> fingerprints = ExecutionBudgetObservation.Fingerprints(states, current.AcceptedExitReceipt!.RunId);
                HashSet<string> historical = budget.Reservations.SelectMany(x => x.PredecessorObservationFingerprints).ToHashSet(StringComparer.Ordinal);
                foreach (ExecutionRunBudgetReservation prior in budget.Reservations.Where(x => x.RunId != current.AcceptedExitReceipt.RunId))
                    historical.UnionWith(ExecutionBudgetObservation.Fingerprints(states, prior.RunId));
                if (fingerprints.Count == 0 || fingerprints.All(historical.Contains))
                    return Result(ExecutionBudgetAdvanceDisposition.NoProgress, "budget.no_observation_novelty");
                ExecutionRunBudgetReservation predecessor = budget.Reservations.Single(x => x.RunId == current.AcceptedExitReceipt.RunId);
                AgentRunJobPayload anchor = predecessor.RealControl.SourceRequestId == current.Start!.RequestId
                    ? current.StartPayload!.Payload
                    : current.ContinuationPayloads.Single(x => x.RequestId == predecessor.RealControl.SourceRequestId).Payload;
                AgentRunJobPayload initial = current.StartPayload!.Payload;
                AgentRunRequest original = initial.RunRequest!;
                AgentRunRequest next = original with
                {
                    UserMessage = anchor.RunRequest!.UserMessage,
                    Options = original.Options! with { RunId = null, ExecutionAdmission = null }
                };
                operation = new(request.Scope, request.AgentExecutionId, requestId, request.ExpectedExecutionVersion,
                    request.PredecessorExitReceiptId, ExecutionContinuationIntent.BudgetSegment, initial.Agent, next);
            }
            AgentExecutionContinuationResult result = await continuation.ContinueBudgetSegmentAsync(operation, cancellationToken);
            AgentExecutionSnapshot? final = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            BudgetSegmentActivationProof? proof = final is null || result.Request is null ? null :
                ExecutionIterationBudgetRules.CreateSegmentProof(final, result.Request.Plan.AdmissionId);
            return new(result.Disposition switch
            {
                AgentExecutionContinuationDisposition.JobSubmitted => ExecutionBudgetAdvanceDisposition.JobSubmitted,
                AgentExecutionContinuationDisposition.NeedApproval => ExecutionBudgetAdvanceDisposition.NeedApproval,
                AgentExecutionContinuationDisposition.NeedReconciliation => ExecutionBudgetAdvanceDisposition.NeedReconciliation,
                AgentExecutionContinuationDisposition.Conflict => ExecutionBudgetAdvanceDisposition.Conflict,
                _ => ExecutionBudgetAdvanceDisposition.Unknown
            }, proof, result.Job, result.Issues);
        }
        catch (ExecutionBudgetAuthorizationException exception)
        {
            return Result(exception.Disposition switch
            {
                ExecutionContinuationAuthorizationDisposition.NeedHumanInput => ExecutionBudgetAdvanceDisposition.NeedHumanInput,
                ExecutionContinuationAuthorizationDisposition.Revoked => ExecutionBudgetAdvanceDisposition.AuthorizationDenied,
                ExecutionContinuationAuthorizationDisposition.Conflict => ExecutionBudgetAdvanceDisposition.Conflict,
                _ => ExecutionBudgetAdvanceDisposition.Unknown
            }, "budget.authorization_blocked");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(ExecutionBudgetAdvanceDisposition.Unknown, "budget.observation_timeout");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Diagnostics contain codes and identities only; never exception text or source content.
            return Result(ExecutionBudgetAdvanceDisposition.Unknown, "budget.observation_unavailable");
        }
    }

    private static ExecutionBudgetAdvanceResult Result(ExecutionBudgetAdvanceDisposition disposition, string issue) =>
        new(disposition, Issues: [issue]);
}
