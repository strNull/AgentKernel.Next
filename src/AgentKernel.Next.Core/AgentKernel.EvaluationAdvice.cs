using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    /// <summary>Reads advice for an exact authorized verification boundary. Consumers also compare
    /// the returned ProjectionDigest with their frozen input before using the advice. Never starts an evaluation.</summary>
    public Task<ExecutionEvaluationAdviceQueryResult> GetExecutionEvaluationAdviceAsync(
        ExecutionVerificationRequest request, string manifestIdentity, CancellationToken cancellationToken = default) =>
        VerificationCoordinator is { } coordinator
            ? coordinator.QueryAdviceAsync(request, manifestIdentity, cancellationToken)
            : Task.FromResult(new ExecutionEvaluationAdviceQueryResult(ExecutionEvaluationAdviceQueryDisposition.Missing));
}

public sealed partial class AgentKernelBuilder
{
    private IExecutionEvaluationAdviceInputSource? _evaluationAdviceInputs;
    private IExecutionEvaluationAdviceAuthorization? _evaluationAdviceAuthorization;
    private SingleSubmissionModelTransport? _evaluationAdviceTransport;
    private IEvaluationAdviceModel? _evaluationAdviceTestModel;

    /// <summary>Registers frozen evidence and purpose-limited model authorization.
    /// The caller owns the explicit single-submission transport lifetime.</summary>
    public AgentKernelBuilder WithExecutionEvaluationAdvice(IExecutionEvaluationAdviceInputSource inputs,
        IExecutionEvaluationAdviceAuthorization authorization, SingleSubmissionModelTransport transport)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(transport);
        if (_evaluationAdviceInputs is not null)
            throw new InvalidOperationException("Execution evaluation advice is already configured.");
        _evaluationAdviceInputs = inputs;
        _evaluationAdviceAuthorization = authorization;
        _evaluationAdviceTransport = transport;
        return this;
    }

    internal AgentKernelBuilder WithExecutionEvaluationAdviceModelForTesting(IEvaluationAdviceModel model)
    {
        _evaluationAdviceTestModel = model ?? throw new ArgumentNullException(nameof(model));
        return this;
    }
}
