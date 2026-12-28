namespace AgentKernel.Next.Abstractions;

/// <summary>Only Charged acknowledges an Unused-to-Charged transition to its winning caller.</summary>
internal enum EvaluationAdviceWriteDisposition
{
    Unavailable, Charged, Finished, Existing, SpentForAnotherBoundary, Stale, Conflict
}

/// <summary>Private joint storage capability. The facade separately authorizes access to results.</summary>
internal interface IExecutionEvaluationAdviceStore : IAgentExecutionVerificationFeedbackStore
{
    ExecutionBudgetStoreDescriptor EvaluationAdviceStoreDescriptor { get; }
    Task<EvaluationAdviceWriteDisposition> TryChargeOnceAsync(EvaluationDispatchContext context,
        ExecutionBudgetStorageReadiness readiness, CancellationToken cancellationToken = default);
    Task<EvaluationAdviceWriteDisposition> TryFinishAsync(EvaluationDispatchContext context,
        ExecutionBudgetStorageReadiness readiness, ExecutionEvaluationAdviceRecord completed,
        CancellationToken cancellationToken = default);
}
