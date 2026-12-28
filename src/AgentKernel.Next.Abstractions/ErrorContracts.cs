namespace AgentKernel.Next.Abstractions;

/// <summary>
/// Kernel 标准错误分类。
/// </summary>
public enum AgentKernelErrorCategory
{
    Unknown = 0,
    Validation = 1,
    PermissionDenied = 2,
    NotFound = 3,
    Timeout = 4,
    Cancelled = 5,
    Process = 6,
    Unsupported = 7,
    Provider = 8,
    Configuration = 9,
    Policy = 10,
    Persistence = 11,
    Internal = 12
}

/// <summary>
/// Kernel 标准错误严重程度。
/// </summary>
public enum AgentKernelErrorSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

/// <summary>
/// Kernel 内部、Host UI 和审计记录共享的标准错误描述。
/// </summary>
public sealed record AgentKernelError(
    string Code,
    AgentKernelErrorCategory Category,
    string Message,
    AgentKernelErrorSeverity Severity = AgentKernelErrorSeverity.Error,
    bool IsRetryable = false,
    bool IsUserVisible = true,
    string? Source = null,
    string? ExceptionType = null,
    int? StatusCode = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 从事件、审计记录或后台任务中读出的标准错误实例。
/// </summary>
public sealed record AgentKernelErrorOccurrence(
    AgentKernelError Error,
    DateTimeOffset OccurredAtUtc,
    string SourceType,
    string SourceId,
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null);

/// <summary>
/// 查询标准 Kernel 错误实例的条件。
/// </summary>
public sealed record AgentKernelErrorQuery(
    string? SessionId = null,
    string? ThreadId = null,
    string? AgentId = null,
    AgentKernelErrorCategory? Category = null,
    string? Code = null,
    string? SourceType = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100);

/// <summary>
/// Kernel 标准错误码。
/// </summary>
public static class AgentKernelErrorCodes
{
    public const string Unknown = "kernel.error.unknown";
    public const string Validation = "kernel.error.validation";
    public const string PermissionDenied = "kernel.error.permissionDenied";
    public const string NotFound = "kernel.error.notFound";
    public const string Timeout = "kernel.error.timeout";
    public const string Cancelled = "kernel.error.cancelled";
    public const string ProcessFailed = "kernel.error.processFailed";
    public const string Unsupported = "kernel.error.unsupported";
    public const string Provider = "kernel.error.provider";
    public const string ProviderRateLimited = "kernel.error.provider.rateLimited";
    public const string ProviderUnavailable = "kernel.error.provider.unavailable";
    public const string Configuration = "kernel.error.configuration";
    public const string Policy = "kernel.error.policy";
    public const string IterationLimit = "kernel.error.policy.iterationLimit";
    public const string ToolUseRequired = "kernel.error.policy.toolUseRequired";
    public const string Persistence = "kernel.error.persistence";
    public const string Internal = "kernel.error.internal";
}

/// <summary>
/// Kernel 标准错误 metadata 字段名。
/// </summary>
public static class AgentKernelErrorMetadataKeys
{
    public const string ErrorCode = "errorCode";
    public const string ErrorCategory = "errorCategory";
    public const string ErrorSeverity = "errorSeverity";
    public const string ErrorMessage = "errorMessage";
    public const string IsRetryable = "isRetryable";
    public const string IsUserVisible = "isUserVisible";
    public const string ErrorSource = "errorSource";
    public const string ExceptionType = "exceptionType";
    public const string StatusCode = "statusCode";
    public const string HasKernelError = "hasKernelError";
    public const string KernelErrorSummary = "kernelErrorSummary";
}

/// <summary>
/// 把现有异常、工具结果和 Job 状态投影成标准错误。
/// </summary>
public static class AgentKernelErrorFactory
{
    public static AgentKernelError FromToolResult(
        ToolResult result,
        string? source = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        string code = result.Code ?? ToolExecutionResultCodes.FromResult(result.Success, result.FailureKind);
        return new AgentKernelError(
            code,
            MapToolFailureCategory(result.FailureKind),
            result.Error ?? result.Output,
            Severity: result.Success ? AgentKernelErrorSeverity.Info : AgentKernelErrorSeverity.Error,
            IsRetryable: IsRetryableToolFailure(result.FailureKind),
            IsUserVisible: result.FailureKind is not ToolExecutionFailureKind.Exception,
            Source: source ?? result.ToolId,
            Metadata: CreateToolMetadata(result));
    }

    public static AgentKernelError FromException(
        Exception exception,
        string? source = null,
        bool isRetryable = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is ModelProviderException providerException)
        {
            return FromModelProviderException(providerException, source, isRetryable);
        }

        if (exception is OperationCanceledException)
        {
            return new AgentKernelError(
                AgentKernelErrorCodes.Cancelled,
                AgentKernelErrorCategory.Cancelled,
                exception.Message,
                Severity: AgentKernelErrorSeverity.Warning,
                IsRetryable: false,
                Source: source,
                ExceptionType: exception.GetType().FullName);
        }

        if (exception is TimeoutException)
        {
            return new AgentKernelError(
                AgentKernelErrorCodes.Timeout,
                AgentKernelErrorCategory.Timeout,
                exception.Message,
                IsRetryable: true,
                Source: source,
                ExceptionType: exception.GetType().FullName);
        }

        if (exception is InvalidOperationException)
        {
            return new AgentKernelError(
                AgentKernelErrorCodes.Configuration,
                AgentKernelErrorCategory.Configuration,
                exception.Message,
                IsRetryable: isRetryable,
                IsUserVisible: false,
                Source: source,
                ExceptionType: exception.GetType().FullName);
        }

        return new AgentKernelError(
            AgentKernelErrorCodes.Internal,
            AgentKernelErrorCategory.Internal,
            exception.Message,
            IsRetryable: isRetryable,
            IsUserVisible: false,
            Source: source,
            ExceptionType: exception.GetType().FullName);
    }

    public static AgentKernelError? FromJob(
        AgentRunJobDescriptor job,
        string? source = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.Error))
        {
            return null;
        }

        AgentKernelErrorCategory category = job.Status switch
        {
            AgentRunJobStatus.Cancelled or AgentRunJobStatus.CancelRequested => AgentKernelErrorCategory.Cancelled,
            AgentRunJobStatus.Suspended or AgentRunJobStatus.SuspendRequested => AgentKernelErrorCategory.Policy,
            _ => AgentKernelErrorCategory.Internal
        };

        return new AgentKernelError(
            category == AgentKernelErrorCategory.Cancelled ? AgentKernelErrorCodes.Cancelled : AgentKernelErrorCodes.Internal,
            category,
            job.Error,
            IsRetryable: job.Status == AgentRunJobStatus.Queued && job.NextAttemptAtUtc is not null,
            Source: source ?? "job",
            Metadata: new Dictionary<string, string>
            {
                [AgentRunJobMetadataKeys.JobId] = job.JobId,
                [AgentRunJobMetadataKeys.JobStatus] = job.Status.ToString(),
                [AgentRunJobMetadataKeys.Attempt] = job.Attempt.ToString()
            });
    }

    private static AgentKernelError FromModelProviderException(
        ModelProviderException exception,
        string? source,
        bool isRetryable)
    {
        int? statusCode = exception.StatusCode;
        string code = statusCode switch
        {
            429 => AgentKernelErrorCodes.ProviderRateLimited,
            >= 500 => AgentKernelErrorCodes.ProviderUnavailable,
            _ => AgentKernelErrorCodes.Provider
        };

        return new AgentKernelError(
            code,
            AgentKernelErrorCategory.Provider,
            exception.Message,
            IsRetryable: isRetryable || statusCode is 408 or 409 or 425 or 429 or >= 500,
            Source: source ?? exception.ProviderName,
            ExceptionType: exception.GetType().FullName,
            StatusCode: statusCode,
            Metadata: new Dictionary<string, string>
            {
                [ModelInvocationMetadataKeys.ProviderName] = exception.ProviderName
            });
    }

    private static AgentKernelErrorCategory MapToolFailureCategory(ToolExecutionFailureKind failureKind)
    {
        return failureKind switch
        {
            ToolExecutionFailureKind.None => AgentKernelErrorCategory.Unknown,
            ToolExecutionFailureKind.InvalidArguments => AgentKernelErrorCategory.Validation,
            ToolExecutionFailureKind.PermissionDenied => AgentKernelErrorCategory.PermissionDenied,
            ToolExecutionFailureKind.NotFound => AgentKernelErrorCategory.NotFound,
            ToolExecutionFailureKind.Timeout => AgentKernelErrorCategory.Timeout,
            ToolExecutionFailureKind.Cancelled => AgentKernelErrorCategory.Cancelled,
            ToolExecutionFailureKind.ProcessFailed => AgentKernelErrorCategory.Process,
            ToolExecutionFailureKind.Unsupported => AgentKernelErrorCategory.Unsupported,
            ToolExecutionFailureKind.Exception => AgentKernelErrorCategory.Internal,
            _ => AgentKernelErrorCategory.Unknown
        };
    }

    private static bool IsRetryableToolFailure(ToolExecutionFailureKind failureKind)
    {
        return failureKind is ToolExecutionFailureKind.Timeout
            or ToolExecutionFailureKind.ProcessFailed
            or ToolExecutionFailureKind.Exception;
    }

    private static IReadOnlyDictionary<string, string> CreateToolMetadata(ToolResult result)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [OrchestrationEventMetadataKeys.ToolId] = result.ToolId,
            [OrchestrationEventMetadataKeys.CallId] = result.CallId,
            [ToolExecutionMetadataKeys.FailureKind] = result.FailureKind.ToString()
        };

        if (result.ExitCode is not null)
        {
            metadata[ToolExecutionMetadataKeys.ExitCode] = result.ExitCode.Value.ToString();
        }

        if (result.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in result.Metadata)
            {
                metadata[pair.Key] = pair.Value;
            }
        }

        return metadata;
    }
}

/// <summary>
/// AgentKernelError 的审计 metadata 辅助方法。
/// </summary>
public static class AgentKernelErrorMetadataExtensions
{
    public static IReadOnlyDictionary<string, string> ToMetadata(
        this AgentKernelError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentKernelErrorMetadataKeys.ErrorCode] = error.Code,
            [AgentKernelErrorMetadataKeys.ErrorCategory] = error.Category.ToString(),
            [AgentKernelErrorMetadataKeys.ErrorSeverity] = error.Severity.ToString(),
            [AgentKernelErrorMetadataKeys.ErrorMessage] = error.Message,
            [AgentKernelErrorMetadataKeys.IsRetryable] = error.IsRetryable.ToString(),
            [AgentKernelErrorMetadataKeys.IsUserVisible] = error.IsUserVisible.ToString()
        };

        if (!string.IsNullOrWhiteSpace(error.Source))
        {
            metadata[AgentKernelErrorMetadataKeys.ErrorSource] = error.Source;
        }

        if (!string.IsNullOrWhiteSpace(error.ExceptionType))
        {
            metadata[AgentKernelErrorMetadataKeys.ExceptionType] = error.ExceptionType;
        }

        if (error.StatusCode is not null)
        {
            metadata[AgentKernelErrorMetadataKeys.StatusCode] = error.StatusCode.Value.ToString();
        }

        if (error.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in error.Metadata)
            {
                if (!metadata.ContainsKey(pair.Key))
                {
                    metadata[pair.Key] = pair.Value;
                }
            }
        }

        return metadata;
    }

    public static bool TryReadKernelError(
        this IReadOnlyDictionary<string, string>? metadata,
        out AgentKernelError? error)
    {
        return TryReadKernelError(metadata, null, out error);
    }

    public static bool TryReadKernelError(
        this IReadOnlyDictionary<string, string>? metadata,
        string? fallbackMessage,
        out AgentKernelError? error)
    {
        error = null;
        if (metadata is null ||
            !metadata.TryGetValue(AgentKernelErrorMetadataKeys.ErrorCode, out string? code) ||
            string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        AgentKernelErrorCategory category = ReadEnum(
            metadata,
            AgentKernelErrorMetadataKeys.ErrorCategory,
            AgentKernelErrorCategory.Unknown);
        AgentKernelErrorSeverity severity = ReadEnum(
            metadata,
            AgentKernelErrorMetadataKeys.ErrorSeverity,
            AgentKernelErrorSeverity.Error);
        bool isRetryable = ReadBool(metadata, AgentKernelErrorMetadataKeys.IsRetryable);
        bool isUserVisible = !metadata.TryGetValue(AgentKernelErrorMetadataKeys.IsUserVisible, out string? userVisibleText) ||
                             !bool.TryParse(userVisibleText, out bool userVisible) ||
                             userVisible;
        int? statusCode = ReadInt(metadata, AgentKernelErrorMetadataKeys.StatusCode);
        string message = ReadString(metadata, AgentKernelErrorMetadataKeys.ErrorMessage)
                         ?? fallbackMessage
                         ?? code;

        error = new AgentKernelError(
            code,
            category,
            message,
            severity,
            isRetryable,
            isUserVisible,
            ReadString(metadata, AgentKernelErrorMetadataKeys.ErrorSource),
            ReadString(metadata, AgentKernelErrorMetadataKeys.ExceptionType),
            statusCode,
            CopyCustomMetadata(metadata));
        return true;
    }

    private static TEnum ReadEnum<TEnum>(
        IReadOnlyDictionary<string, string> metadata,
        string key,
        TEnum fallback)
        where TEnum : struct
    {
        return metadata.TryGetValue(key, out string? value) &&
               Enum.TryParse(value, ignoreCase: true, out TEnum parsed)
            ? parsed
            : fallback;
    }

    private static bool ReadBool(
        IReadOnlyDictionary<string, string> metadata,
        string key)
    {
        return metadata.TryGetValue(key, out string? value) &&
               bool.TryParse(value, out bool parsed) &&
               parsed;
    }

    private static int? ReadInt(
        IReadOnlyDictionary<string, string> metadata,
        string key)
    {
        return metadata.TryGetValue(key, out string? value) &&
               int.TryParse(value, out int parsed)
            ? parsed
            : null;
    }

    private static string? ReadString(
        IReadOnlyDictionary<string, string> metadata,
        string key)
    {
        return metadata.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    private static IReadOnlyDictionary<string, string> CopyCustomMetadata(
        IReadOnlyDictionary<string, string> metadata)
    {
        HashSet<string> standardKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            AgentKernelErrorMetadataKeys.ErrorCode,
            AgentKernelErrorMetadataKeys.ErrorCategory,
            AgentKernelErrorMetadataKeys.ErrorSeverity,
            AgentKernelErrorMetadataKeys.ErrorMessage,
            AgentKernelErrorMetadataKeys.IsRetryable,
            AgentKernelErrorMetadataKeys.IsUserVisible,
            AgentKernelErrorMetadataKeys.ErrorSource,
            AgentKernelErrorMetadataKeys.ExceptionType,
            AgentKernelErrorMetadataKeys.StatusCode
        };
        Dictionary<string, string> custom = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> pair in metadata)
        {
            if (!standardKeys.Contains(pair.Key))
            {
                custom[pair.Key] = pair.Value;
            }
        }

        return custom;
    }
}
