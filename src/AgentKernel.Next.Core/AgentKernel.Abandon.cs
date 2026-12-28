using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    /// <summary>Permanently forbids future execution, without reconciling effects or stopping a worker.
    /// The Host must redact SanitizedReason before submission; no reason text is emitted in diagnostics.
    /// This first slice requires a completed managed delivery with an exact accepted boundary.
    /// Mixed/unattributable same-thread authority history fails closed; it is not inferred to belong
    /// to the current execution. Bare identities and direct deliveries are not supported.</summary>
    public async Task<AgentExecutionAbandonResult> AbandonAgentExecutionAsync(
        AgentExecutionAbandonRequest request, CancellationToken cancellationToken = default)
    {
        AgentExecutionAbandonRules.Validate(request);
        if (AgentExecutionStore is not IAgentExecutionAbandonStore store ||
            !ReferenceEquals(AgentExecutionStore, AgentExecutionJobStore))
            return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.joint_authority_unavailable"]);
        try
        {
            AgentExecutionSnapshot? current = await store.GetAsync(request.Scope, request.AgentExecutionId, cancellationToken);
            if (current is null) return new(AgentExecutionAbandonDisposition.NotFound, []);
            // Historical success survives lost responses and does not need renewed permission.
            if (current.Abandon is not null)
                return await ObserveAbandonEffectsAsync(
                    AgentExecutionAbandonRules.Apply(current, request, []), cancellationToken);
            AgentExecutionAbandonResult observed = await ObserveAbandonEffectsAsync(
                new(AgentExecutionAbandonDisposition.Unknown, [], current), cancellationToken);
            if (observed.Issues.Count > 0) return observed;
            AgentExecutionAbandonResult result = await store.TryAbandonAsync(request, cancellationToken);
            return result with { UnresolvedToolExecutionIds = observed.UnresolvedToolExecutionIds };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A write may have committed before a transport/read failure. Retry the exact request.
            return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.authority_unreadable"]);
        }
    }

    /// <summary>Reads the durable operation and original effect authority. Never resumes or reconciles.</summary>
    public async Task<AgentExecutionAbandonResult> DiagnoseAgentExecutionAbandonAsync(
        AgentExecutionScope scope, string executionId, string requestId, CancellationToken cancellationToken = default)
    {
        AgentExecutionStoreRules.ValidateScope(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        try
        {
            AgentExecutionSnapshot? current = AgentExecutionStore is null ? null :
                await AgentExecutionStore.GetAsync(scope, executionId, cancellationToken);
            if (current is null) return new(AgentExecutionAbandonDisposition.NotFound, []);
            if (current.Abandon is not { } operation || operation.Request.RequestId != requestId)
                return new(AgentExecutionAbandonDisposition.NotFound, [], current);
            if (current.Record.LifecycleState != AgentExecutionLifecycleState.Abandoned ||
                operation.Request.Scope != scope || operation.Request.AgentExecutionId != executionId ||
                operation.CommittedExecutionVersion != current.Record.Version)
                return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.record_inconsistent"], current);
            return await ObserveAbandonEffectsAsync(new(AgentExecutionAbandonDisposition.Abandoned, [], current), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(AgentExecutionAbandonDisposition.Unknown, ["abandon.authority_unreadable"]);
        }
    }

    private async Task<AgentExecutionAbandonResult> ObserveAbandonEffectsAsync(
        AgentExecutionAbandonResult result, CancellationToken cancellationToken)
    {
        if (result.Snapshot is not { } current || result.Disposition == AgentExecutionAbandonDisposition.Conflict)
            return result;
        // This list is a live projection, never persisted as a second ToolExecution authority.
        List<string> issues = [.. result.Issues];
        List<string> unresolved = [];
        try
        {
            if (AgentExecutionAuthorityToolStore is null)
                issues.Add("abandon.tool_authority_unavailable");
            else
            {
                AgentExecutionReferences references = ExecutionBoundaryRules.Union(current.References,
                    current.Admission?.Boundary?.RuntimeReferences ?? AgentExecutionReferences.Empty);
                IReadOnlyList<ToolExecutionState> tools = await AgentExecutionAuthorityToolStore.QueryToolExecutionStatesAsync(
                    new(current.Scope.SessionId, current.Record.PrimaryThreadId, current.Scope.AgentId, Take: 1000), cancellationToken);
                if (tools.Count >= 1000) issues.Add("abandon.tool_query_incomplete");
                if (references.ToolExecutionIds.Any(id => !tools.Any(t => t.ExecutionId == id)))
                    issues.Add("abandon.tool_authority_missing");
                foreach (ToolExecutionState tool in tools)
                {
                    if (tool.Preparation.SessionId != current.Scope.SessionId ||
                        tool.Preparation.AgentId != current.Scope.AgentId ||
                        tool.Preparation.ThreadId != current.Record.PrimaryThreadId ||
                        !references.RunIds.Contains(tool.Preparation.RunId, StringComparer.Ordinal))
                        issues.Add("abandon.tool_scope_unproven");
                    if (tool.EffectKnowledge == ToolEffectKnowledge.Unknown ||
                        !ToolExecutionStateRules.IsCoherentTerminal(tool)) unresolved.Add(tool.ExecutionId);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            issues.Add("abandon.tool_authority_unreadable");
        }
        return result with
        {
            Issues = issues.Distinct(StringComparer.Ordinal).ToArray(),
            UnresolvedToolExecutionIds = issues.Count == 0 ? unresolved.ToArray() : null
        };
    }
}
