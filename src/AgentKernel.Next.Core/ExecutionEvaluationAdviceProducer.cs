using System.Text;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

internal sealed record AdviceProductionCheck(bool Conflict = false, string? ExpectedManifestIdentity = null);

/// <summary>Produces at most one immutable advice receipt from an already reserved Execution slot.</summary>
internal sealed class ExecutionEvaluationAdviceProducer(IExecutionEvaluationAdviceStore store,
    IExecutionEvaluationAdviceInputSource inputs, IExecutionEvaluationAdviceAuthorization authorization,
    IEvaluationAdviceModel model)
{
    internal async Task<AdviceProductionCheck> ProduceAsync(AgentExecutionSnapshot current,
        ExecutionVerificationRequest request,
        Func<ExecutionVerificationRequest, CancellationToken, Task<AgentExecutionSnapshot?>> readAuthorizedBoundary,
        CancellationToken cancellationToken)
    {
        if (current.IterationBudget?.Policy.EvaluationAdvicePolicy is not { } policy)
            return new();
        ExecutionEvaluationAdviceRecord? existing = current.IterationBudget.EvaluationAdviceSlot;
        if (existing is null) return new(true);
        if (existing.State != ExecutionEvaluationAdviceState.Unused)
            return Existing(existing, request);

        EvaluationAdviceInputResult resultInput;
        try
        {
            resultInput = await BoundedAsync(token => inputs.GetFrozenInputAsync(request, token), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new(); }

        if (resultInput?.Disposition == EvaluationAdviceInputDisposition.Conflict) return new(true);
        if (resultInput?.Disposition != EvaluationAdviceInputDisposition.Frozen) return new();
        FrozenEvaluationInput input;
        try
        {
            // Copy before any asynchronous authorization. Host-owned lists never reach the sender.
            input = FreezeInput(resultInput.Input ?? throw new ArgumentException("Missing evaluation input."));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new(true); }
        if (input.Request != request || !ExecutionEvaluationAdviceRules.ValidateInput(input)) return new(true);
        string manifest = input.Manifest.ManifestIdentity;

        ExecutionBudgetRuntimeBinding runtime = current.IterationBudget.Environment.Runtime;
        EvaluationDispatchContext context = new(request,
            ExecutionEvaluationAdviceRules.EvaluationId(input, policy, runtime), manifest,
            input.ProjectionDigest, runtime, policy);
        PreparedEvaluationAdviceCall? call;
        try { call = model.Prepare(input, runtime, context.EvaluationId); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return new(false, manifest); }
        if (call is null || !await AuthorizedAsync(context, cancellationToken)) return new(false, manifest);

        current = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
        if (current.IterationBudget?.Policy.EvaluationAdvicePolicy != policy ||
            current.IterationBudget.Environment.Runtime != runtime)
            return new(true, manifest);
        ExecutionBudgetStorageReadiness readiness = current.IterationBudget.StorageReadiness;
        EvaluationAdviceWriteDisposition charged;
        try { charged = await store.TryChargeOnceAsync(context, readiness, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A missing acknowledgement is never permission to dispatch or replace the record.
            return new(false, manifest);
        }
        if (charged != EvaluationAdviceWriteDisposition.Charged)
        {
            current = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
            var prior = current.IterationBudget?.EvaluationAdviceSlot;
            if (prior?.Context is { } priorContext && priorContext.Request.VerificationRequestId == request.VerificationRequestId &&
                priorContext.ManifestIdentity != manifest)
                return new(true, manifest);
            return new(false, manifest);
        }

        ExecutionEvaluationAdviceRecord? owned = null;
        try
        {
            // A successful charge changes only the private child version. Read its durable winner.
            current = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
            owned = current.IterationBudget?.EvaluationAdviceSlot;
            if (owned?.State != ExecutionEvaluationAdviceState.Charged || owned.Context != context)
                throw BoundaryChanged();
            if (!await AuthorizedAsync(context, cancellationToken))
            {
                await MarkUnknownAsync(context, readiness, owned, "evaluation_advice.authorization_unavailable");
                return new(false, manifest);
            }
            _ = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
            cancellationToken.ThrowIfCancellationRequested();
            EvaluationAdviceModelResult result = await call.InvokeAsync(cancellationToken);
            var advice = FreezeAdvice(result.Advice);
            if (!ExecutionEvaluationAdviceRules.ValidAdvice(advice) ||
                advice.EvidenceIndices.Any(index => !input.Projection.Any(source => source.EvidenceIndex == index)))
                throw new InvalidOperationException("evaluation_advice.invalid_result");
            cancellationToken.ThrowIfCancellationRequested();
            _ = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
            // Revocation during the physical call also prevents publishing the returned advice.
            if (!await AuthorizedAsync(context, cancellationToken))
            {
                await MarkUnknownAsync(context, readiness, owned, "evaluation_advice.authorization_unavailable");
                return new(false, manifest);
            }
            _ = await readAuthorizedBoundary(request, cancellationToken) ?? throw BoundaryChanged();
            var completed = owned with
            {
                Version = owned.Version + 1,
                State = ExecutionEvaluationAdviceState.Recorded,
                Advice = advice,
                FromModel = result.FromModel,
                AdviceDigest = ExecutionEvaluationAdviceRules.AdviceDigest(advice, result.FromModel),
                DiagnosticCode = result.FromModel ? null : "evaluation_advice.output_unavailable",
                UpdatedAtUtc = Later(owned.UpdatedAtUtc)
            };
            // An unknown write outcome leaves the original Charged/Recorded fact for read-only recovery.
            await store.TryFinishAsync(context, readiness, completed, cancellationToken);
            return new(false, manifest);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (owned is not null)
                await MarkUnknownAsync(context, readiness, owned, cancellationToken.IsCancellationRequested
                    ? "evaluation_advice.cancelled" : "evaluation_advice.outcome_unknown");
            if (cancellationToken.IsCancellationRequested) cancellationToken.ThrowIfCancellationRequested();
            return new(false, manifest);
        }
    }

    internal static async Task<ExecutionEvaluationAdviceQueryResult> QueryAsync(ExecutionVerificationRequest request,
        string manifestIdentity,
        Func<ExecutionVerificationRequest, CancellationToken, Task<AgentExecutionSnapshot?>> readAuthorizedBoundary,
        CancellationToken cancellationToken)
    {
        AgentExecutionSnapshot? current;
        try { current = await readAuthorizedBoundary(request, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        { return new(ExecutionEvaluationAdviceQueryDisposition.Denied); }
        if (current is null) return new(ExecutionEvaluationAdviceQueryDisposition.Stale);
        var record = current.IterationBudget?.EvaluationAdviceSlot;
        if (record is null || record.State == ExecutionEvaluationAdviceState.Unused)
            return new(ExecutionEvaluationAdviceQueryDisposition.Missing);
        if (record.Context is not { } context) return new(ExecutionEvaluationAdviceQueryDisposition.Conflict);
        if (context.Request.VerificationRequestId != request.VerificationRequestId)
            return new(ExecutionEvaluationAdviceQueryDisposition.Stale);
        if (context.Request != request || context.ManifestIdentity != manifestIdentity ||
            context.Policy != current.IterationBudget!.Policy.EvaluationAdvicePolicy ||
            context.Runtime != current.IterationBudget.Environment.Runtime)
            return new(ExecutionEvaluationAdviceQueryDisposition.Conflict);
        if (record.State != ExecutionEvaluationAdviceState.Recorded)
            return new(ExecutionEvaluationAdviceQueryDisposition.PendingOrUnknown);
        var detached = record with { Advice = FreezeAdvice(record.Advice!) };
        return new(ExecutionEvaluationAdviceQueryDisposition.Recorded, detached);
    }

    internal static AdviceProductionCheck Existing(ExecutionEvaluationAdviceRecord existing, ExecutionVerificationRequest request)
    {
        if (existing.Context is not { } context) return new(true);
        // A later valid execution boundary can still complete via the ordinary deterministic verifier.
        if (context.Request.VerificationRequestId != request.VerificationRequestId) return new();
        return new(context.Request != request, context.ManifestIdentity);
    }

    private async Task<bool> AuthorizedAsync(EvaluationDispatchContext context, CancellationToken cancellationToken)
    {
        try
        {
            var result = await BoundedAsync(token => authorization.AuthorizeDispatchAsync(context, token), cancellationToken);
            return result.ContextIdentity == context.ContextIdentity &&
                result.Disposition == EvaluationAdviceAuthorizationDisposition.Allowed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return false; }
    }

    private async Task MarkUnknownAsync(EvaluationDispatchContext context, ExecutionBudgetStorageReadiness readiness,
        ExecutionEvaluationAdviceRecord owned, string code)
    {
        using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(2));
        try
        {
            await store.TryFinishAsync(context, readiness, owned with
            {
                Version = owned.Version + 1,
                State = ExecutionEvaluationAdviceState.Unknown,
                Advice = null, AdviceDigest = null, FromModel = false, DiagnosticCode = code,
                UpdatedAtUtc = Later(owned.UpdatedAtUtc)
            }, cleanup.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    internal static FrozenEvaluationInput FreezeInput(FrozenEvaluationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Manifest);
        ArgumentNullException.ThrowIfNull(input.Request);
        var evidence = CopyBounded(input.Manifest.Evidence, 64, item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            foreach (string? value in new[] { item.ProducerAuthority, item.ProducerId, item.ProducerRevision,
                item.TargetIdentity, item.SourceVersion, item.ContentIdentity, item.CausalCoverageIdentity,
                item.ObservationGrantRef, item.ObservationGrantRevision, item.InvocationId, item.ToolExecutionId, item.ApprovalId,
                item.AgentExecutionId, item.RunId, item.Scope?.AgentId, item.Scope?.SessionId })
                if (value is { Length: > 2048 }) throw new ArgumentException("Evaluation reference exceeds limit.");
            return item with { };
        });
        int contentBytes = 0;
        var projection = CopyBounded(input.Projection, 64, item =>
        {
            ArgumentNullException.ThrowIfNull(item);
            CheckText(item.Content, 8192);
            contentBytes = checked(contentBytes + Encoding.UTF8.GetByteCount(item.Content));
            if (contentBytes > 65536) throw new ArgumentException("Evaluation projection exceeds limit.");
            return item with { };
        });
        CheckText(input.CriteriaText, 16384);
        foreach (var text in new[] { input.CriteriaContentRef, input.ProjectionRef, input.ProjectionRevision,
            input.ProjectionDigest, input.Manifest.VerificationRequestId, input.Manifest.ManifestIdentity,
            input.Manifest.CriteriaIdentity, input.Manifest.ControlChainIdentity })
            CheckText(text, 2048);
        return input with { Manifest = input.Manifest with { Evidence = evidence }, Projection = projection };
    }

    private static ExecutionEvaluationAdvice FreezeAdvice(ExecutionEvaluationAdvice advice)
    {
        ArgumentNullException.ThrowIfNull(advice);
        return advice with
        {
            EvidenceIndices = CopyBounded(advice.EvidenceIndices, 64, item => item),
            Gaps = CopyBounded(advice.Gaps, 8, item => item)
        };
    }

    private static IReadOnlyList<T> CopyBounded<T>(IEnumerable<T> source, int limit, Func<T, T> copy)
    {
        ArgumentNullException.ThrowIfNull(source);
        List<T> result = [];
        foreach (var item in source)
        {
            if (result.Count >= limit) throw new ArgumentException("Evaluation collection exceeds limit.");
            result.Add(copy(item));
        }
        return result.AsReadOnly();
    }

    private static void CheckText(string text, int maximumBytes)
    {
        if (text is null || text.Length > maximumBytes || Encoding.UTF8.GetByteCount(text) > maximumBytes)
            throw new ArgumentException("Evaluation text exceeds limit.");
    }

    private static DateTimeOffset Later(DateTimeOffset previous)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return now > previous ? now : previous;
    }

    private static InvalidOperationException BoundaryChanged() => new("evaluation_advice.boundary_unavailable");
    private static async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> callback, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await callback(deadline.Token).WaitAsync(deadline.Token);
    }
}
