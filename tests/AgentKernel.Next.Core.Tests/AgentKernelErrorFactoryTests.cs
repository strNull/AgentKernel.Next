using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentKernelErrorFactoryTests
{
    [Fact]
    public void FromToolResult_MapsFailureKindToStandardError()
    {
        ToolResult result = new(
            "call-error",
            "tool.error",
            false,
            "",
            Error: "tool timed out",
            FailureKind: ToolExecutionFailureKind.Timeout,
            Code: ToolExecutionResultCodes.Timeout);

        AgentKernelError error = AgentKernelErrorFactory.FromToolResult(result);
        IReadOnlyDictionary<string, string> metadata = error.ToMetadata();

        Assert.Equal(ToolExecutionResultCodes.Timeout, error.Code);
        Assert.Equal(AgentKernelErrorCategory.Timeout, error.Category);
        Assert.True(error.IsRetryable);
        Assert.Equal("tool.error", error.Source);
        Assert.Equal("Timeout", metadata[AgentKernelErrorMetadataKeys.ErrorCategory]);
        Assert.Equal("tool.error", metadata[OrchestrationEventMetadataKeys.ToolId]);
    }

    [Fact]
    public void FromException_MapsProviderStatusToRetryableError()
    {
        ModelProviderException exception = new(
            "provider-test",
            "rate limited",
            429);

        AgentKernelError error = AgentKernelErrorFactory.FromException(exception);

        Assert.Equal(AgentKernelErrorCodes.ProviderRateLimited, error.Code);
        Assert.Equal(AgentKernelErrorCategory.Provider, error.Category);
        Assert.True(error.IsRetryable);
        Assert.Equal(429, error.StatusCode);
        Assert.Equal("provider-test", error.Source);
    }

    [Fact]
    public void FromJob_ReturnsRetryableErrorForQueuedRetry()
    {
        AgentRunJobDescriptor job = new(
            "job-error",
            AgentRunJobKind.Run,
            AgentRunJobStatus.Queued,
            "agent-error",
            "session-error",
            "thread-error",
            DateTimeOffset.UtcNow,
            Error: "temporary failure",
            NextAttemptAtUtc: DateTimeOffset.UtcNow.AddSeconds(1),
            Attempt: 1);

        AgentKernelError? error = AgentKernelErrorFactory.FromJob(job);

        Assert.NotNull(error);
        Assert.True(error.IsRetryable);
        Assert.Equal("job-error", error.Metadata?[AgentRunJobMetadataKeys.JobId]);
    }

    [Fact]
    public void TryReadKernelError_RehydratesErrorFromMetadata()
    {
        AgentKernelError original = new(
            AgentKernelErrorCodes.ProviderUnavailable,
            AgentKernelErrorCategory.Provider,
            "provider unavailable",
            IsRetryable: true,
            Source: "provider-test",
            ExceptionType: typeof(ModelProviderException).FullName,
            StatusCode: 503,
            Metadata: new Dictionary<string, string>
            {
                [ModelInvocationMetadataKeys.ProviderName] = "provider-test"
            });

        IReadOnlyDictionary<string, string> metadata = original.ToMetadata();
        bool success = metadata.TryReadKernelError(out AgentKernelError? restored);

        Assert.True(success);
        Assert.NotNull(restored);
        Assert.Equal(original.Code, restored.Code);
        Assert.Equal(original.Category, restored.Category);
        Assert.Equal(original.Message, restored.Message);
        Assert.True(restored.IsRetryable);
        Assert.Equal(original.Source, restored.Source);
        Assert.Equal(503, restored.StatusCode);
        Assert.Equal("provider-test", restored.Metadata?[ModelInvocationMetadataKeys.ProviderName]);
    }

    [Fact]
    public void TryReadKernelError_ReturnsFalseWhenMetadataHasNoErrorCode()
    {
        Dictionary<string, string> metadata = new()
        {
            [OrchestrationEventMetadataKeys.ToolId] = "tool.ok"
        };

        bool success = metadata.TryReadKernelError(out AgentKernelError? error);

        Assert.False(success);
        Assert.Null(error);
    }
}
