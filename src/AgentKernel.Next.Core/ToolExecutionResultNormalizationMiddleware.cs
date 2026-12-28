using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Normalizes tool results returned by executors.
/// </summary>
public sealed class ToolExecutionResultNormalizationMiddleware : IToolExecutionMiddleware
{
    public async Task<ToolResult> InvokeAsync(
        ToolExecutionPipelineContext context,
        ToolExecutionDelegate next,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
        ToolResult result = await next(context, cancellationToken);
        DateTimeOffset completedAtUtc = DateTimeOffset.UtcNow;

        int? maxOutputChars = context.ToolDefinition.MaxOutputChars is > 0
            ? context.ToolDefinition.MaxOutputChars.Value
            : null;

        string output = NormalizeText(result.Output, maxOutputChars, out bool outputTruncated);
        string? error = NormalizeNullableText(result.Error, maxOutputChars, out bool errorTruncated);
        string? standardOutput = NormalizeNullableText(result.StandardOutput, maxOutputChars, out bool standardOutputTruncated);
        string? standardError = NormalizeNullableText(result.StandardError, maxOutputChars, out bool standardErrorTruncated);

        bool wasTruncated = result.OutputTruncated ||
                            outputTruncated ||
                            errorTruncated ||
                            standardOutputTruncated ||
                            standardErrorTruncated;
        string code = ResolveCode(result);

        ToolResult normalized = result with
        {
            CallId = string.IsNullOrWhiteSpace(result.CallId) ? context.ToolCall.CallId : result.CallId,
            ToolId = string.IsNullOrWhiteSpace(result.ToolId) ? context.ToolDefinition.ToolId : result.ToolId,
            Output = output,
            Error = error,
            StartedAtUtc = result.StartedAtUtc ?? startedAtUtc,
            CompletedAtUtc = result.CompletedAtUtc ?? completedAtUtc,
            StandardOutput = standardOutput,
            StandardError = standardError,
            OutputTruncated = wasTruncated,
            Metadata = MergeResultCode(result.Metadata, code),
            Code = code
        };
        return ToolEffectReportingScope.Current?.NormalizeReport(result, normalized) ?? normalized;
    }

    private static string ResolveCode(ToolResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Code))
        {
            return result.Code;
        }

        if (result.Metadata is not null &&
            result.Metadata.TryGetValue(ToolExecutionMetadataKeys.ResultCode, out string? resultCode) &&
            !string.IsNullOrWhiteSpace(resultCode))
        {
            return resultCode;
        }

        return ToolExecutionResultCodes.FromResult(result.Success, result.FailureKind);
    }

    private static IReadOnlyDictionary<string, string> MergeResultCode(
        IReadOnlyDictionary<string, string>? metadata,
        string code)
    {
        Dictionary<string, string> merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);

        merged[ToolExecutionMetadataKeys.ResultCode] = code;
        return merged;
    }

    private static string NormalizeText(string value, int? maxLength, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(value) || maxLength is null || value.Length <= maxLength.Value)
        {
            return value;
        }

        truncated = true;
        return value[..maxLength.Value];
    }

    private static string? NormalizeNullableText(string? value, int? maxLength, out bool truncated)
    {
        truncated = false;
        if (value is null)
        {
            return null;
        }

        return NormalizeText(value, maxLength, out truncated);
    }
}
