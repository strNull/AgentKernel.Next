using System.Text.Json;
using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// 把一个 Agent 包装成普通工具执行器。
/// </summary>
/// <remarks>
/// 这个适配器只负责通用委托：父 Agent 调用一个工具，工具内部启动子 Agent，
/// 再把子 Agent 的最终回答折叠成 <see cref="ToolResult"/> 返回给父 Agent。
/// 具体的身份和交互方式由宿主组织。
/// </remarks>
public sealed class AgentAsToolExecutor : IToolExecutor
{
    public const string DefaultInputArgumentName = "input";
    public const string DefaultThreadIdArgumentName = "threadId";
    public const int DefaultMaxOutputChars = 12000;

    private readonly IAgentWorkflowRuntime _runtime;
    private readonly AgentProfile _agent;
    private readonly AgentAsToolExecutorOptions _options;

    public AgentAsToolExecutor(
        IAgentWorkflowRuntime runtime,
        AgentProfile agent,
        AgentAsToolExecutorOptions? options = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _options = NormalizeOptions(options ?? new AgentAsToolExecutorOptions());
    }

    /// <summary>
    /// 创建一个标准的 Agent 工具定义，方便 Host 把子 Agent 注册进工具目录。
    /// </summary>
    public static ToolDefinition CreateToolDefinition(
        string toolId,
        AgentProfile agent,
        string? displayName = null,
        string? description = null,
        ToolRiskLevel riskLevel = ToolRiskLevel.Medium,
        bool requiresConfirmation = false,
        string inputArgumentName = DefaultInputArgumentName,
        string threadIdArgumentName = DefaultThreadIdArgumentName,
        string? capabilityId = null,
        CapabilityPermission requiredPermission = CapabilityPermission.Execute,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            throw new ArgumentException("Tool id is required.", nameof(toolId));
        }

        ArgumentNullException.ThrowIfNull(agent);
        if (string.IsNullOrWhiteSpace(inputArgumentName))
        {
            throw new ArgumentException("Input argument name is required.", nameof(inputArgumentName));
        }

        if (string.IsNullOrWhiteSpace(threadIdArgumentName))
        {
            throw new ArgumentException("Thread id argument name is required.", nameof(threadIdArgumentName));
        }

        Dictionary<string, string> resolvedMetadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentAsToolMetadataKeys.DelegatedAgentId] = agent.AgentId,
            [AgentAsToolMetadataKeys.DelegatedAgentName] = agent.DisplayName,
            [AgentAsToolMetadataKeys.InputArgumentName] = inputArgumentName,
            [AgentAsToolMetadataKeys.ThreadIdArgumentName] = threadIdArgumentName
        };

        if (metadata is not null)
        {
            foreach (KeyValuePair<string, string> item in metadata)
            {
                resolvedMetadata[item.Key] = item.Value;
            }
        }

        return new ToolDefinition(
            toolId,
            string.IsNullOrWhiteSpace(displayName) ? $"Delegate to {agent.DisplayName}" : displayName,
            string.IsNullOrWhiteSpace(description)
                ? $"Delegate a bounded task to agent '{agent.DisplayName}'."
                : description,
            riskLevel,
            requiresConfirmation,
            resolvedMetadata,
            BuildParametersJsonSchema(inputArgumentName, threadIdArgumentName),
            capabilityId,
            requiredPermission,
            SideEffectKind: ToolSideEffectKind.Execute);
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(toolCall);
        ArgumentNullException.ThrowIfNull(context);

        if (_options.RejectSelfDelegation &&
            string.Equals(context.Agent.AgentId, _agent.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            return CreateFailure(
                toolCall,
                "Agent cannot delegate to itself through AgentAsToolExecutor.",
                ToolExecutionFailureKind.PermissionDenied,
                AgentAsToolResultCodes.SelfDelegationRejected);
        }

        AgentToolArguments arguments;
        try
        {
            arguments = ParseArguments(toolCall.ArgumentsJson, _options.InputArgumentName, _options.ThreadIdArgumentName);
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException)
        {
            return CreateFailure(
                toolCall,
                exception.Message,
                ToolExecutionFailureKind.InvalidArguments,
                ToolExecutionResultCodes.InvalidArguments);
        }

        string sessionId = ResolveSessionId(context, toolCall);
        IReadOnlyDictionary<string, string> metadata = CreateDelegationMetadata(
            context,
            toolCall,
            sessionId,
            arguments.ThreadId);

        AgentRunRequest request = new(
            sessionId,
            MultimodalMessageFactory.Text(MessageRole.User, arguments.Input, context.Agent.DisplayName),
            arguments.ThreadId,
            metadata);

        AgentRunResult result = await _runtime.RunAsync(_agent, request, progress: null, cancellationToken);
        IReadOnlyDictionary<string, string> resultMetadata = CreateResultMetadata(metadata, result);

        if (!result.IsCompleted)
        {
            return new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                false,
                BuildIncompleteOutput(result),
                "Delegated agent did not complete.",
                resultMetadata,
                FailureKind: ToolExecutionFailureKind.Unsupported,
                Code: result.PendingApproval is null
                    ? AgentAsToolResultCodes.DelegationIncomplete
                    : AgentAsToolResultCodes.DelegationPendingApproval);
        }

        string output = Truncate(
            result.AssistantMessage?.GetPrimaryText() ?? string.Empty,
            _options.MaxOutputChars);

        return new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            true,
            output,
            Metadata: resultMetadata,
            OutputTruncated: output.Length < (result.AssistantMessage?.GetPrimaryText() ?? string.Empty).Length,
            Code: ToolExecutionResultCodes.Succeeded);
    }

    private static AgentAsToolExecutorOptions NormalizeOptions(AgentAsToolExecutorOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.InputArgumentName))
        {
            throw new ArgumentException("Input argument name is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ThreadIdArgumentName))
        {
            throw new ArgumentException("Thread id argument name is required.", nameof(options));
        }

        if (options.MaxOutputChars <= 0)
        {
            throw new ArgumentException("Max output chars must be greater than zero.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SessionIdPrefix))
        {
            throw new ArgumentException("Session id prefix is required.", nameof(options));
        }

        return options;
    }

    private static string BuildParametersJsonSchema(
        string inputArgumentName,
        string threadIdArgumentName)
    {
        Dictionary<string, object?> schema = new()
        {
            ["type"] = "object",
            ["required"] = new[] { inputArgumentName },
            ["additionalProperties"] = false,
            ["properties"] = new Dictionary<string, object?>
            {
                [inputArgumentName] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["minLength"] = 1,
                    ["description"] = "The task or question to delegate to the agent."
                },
                [threadIdArgumentName] = new Dictionary<string, object?>
                {
                    ["type"] = "string",
                    ["minLength"] = 1,
                    ["description"] = "Optional existing delegated thread id to continue."
                }
            }
        };

        return JsonSerializer.Serialize(schema);
    }

    private static AgentToolArguments ParseArguments(
        string argumentsJson,
        string inputArgumentName,
        string threadIdArgumentName)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            throw new ArgumentException("Agent tool arguments must be a JSON object.");
        }

        using JsonDocument document = JsonDocument.Parse(argumentsJson);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Agent tool arguments must be a JSON object.");
        }

        if (!root.TryGetProperty(inputArgumentName, out JsonElement inputElement) ||
            inputElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(inputElement.GetString()))
        {
            throw new ArgumentException($"Agent tool argument '{inputArgumentName}' is required.");
        }

        string? threadId = null;
        if (root.TryGetProperty(threadIdArgumentName, out JsonElement threadElement))
        {
            if (threadElement.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Agent tool argument '{threadIdArgumentName}' must be a string.");
            }

            threadId = string.IsNullOrWhiteSpace(threadElement.GetString())
                ? null
                : threadElement.GetString();
        }

        return new AgentToolArguments(inputElement.GetString()!, threadId);
    }

    private string ResolveSessionId(
        ToolExecutionContext context,
        ToolCall toolCall)
    {
        if (!string.IsNullOrWhiteSpace(_options.SessionId))
        {
            return _options.SessionId!;
        }

        if (_options.UseParentSession)
        {
            return context.Session.SessionId;
        }

        return $"{_options.SessionIdPrefix}-{context.Session.SessionId}-{toolCall.CallId}";
    }

    private IReadOnlyDictionary<string, string> CreateDelegationMetadata(
        ToolExecutionContext context,
        ToolCall toolCall,
        string sessionId,
        string? threadId)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            [AgentAsToolMetadataKeys.ParentSessionId] = context.Session.SessionId,
            [AgentAsToolMetadataKeys.ParentThreadId] = context.Thread.ThreadId,
            [AgentAsToolMetadataKeys.ParentAgentId] = context.Agent.AgentId,
            [AgentAsToolMetadataKeys.ParentToolId] = toolCall.ToolId,
            [AgentAsToolMetadataKeys.ParentCallId] = toolCall.CallId,
            [AgentAsToolMetadataKeys.DelegatedAgentId] = _agent.AgentId,
            [AgentAsToolMetadataKeys.DelegatedAgentName] = _agent.DisplayName,
            [AgentAsToolMetadataKeys.DelegatedSessionId] = sessionId
        };

        if (!string.IsNullOrWhiteSpace(threadId))
        {
            metadata[AgentAsToolMetadataKeys.RequestedDelegatedThreadId] = threadId!;
        }

        if (_options.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> item in _options.Metadata)
            {
                metadata[item.Key] = item.Value;
            }
        }

        return metadata;
    }

    private static IReadOnlyDictionary<string, string> CreateResultMetadata(
        IReadOnlyDictionary<string, string> metadata,
        AgentRunResult result)
    {
        Dictionary<string, string> resultMetadata = new(metadata, StringComparer.OrdinalIgnoreCase)
        {
            [AgentAsToolMetadataKeys.DelegatedThreadId] = result.Thread.ThreadId,
            [AgentAsToolMetadataKeys.DelegatedCompleted] = result.IsCompleted ? "true" : "false",
            [AgentAsToolMetadataKeys.DelegatedToolResultCount] = result.ToolResults.Count.ToString()
        };

        if (result.Checkpoint is not null)
        {
            resultMetadata[AgentAsToolMetadataKeys.DelegatedCheckpointId] = result.Checkpoint.CheckpointId;
        }

        if (result.PendingApproval is not null)
        {
            resultMetadata[AgentAsToolMetadataKeys.DelegatedPendingApprovalId] = result.PendingApproval.ApprovalId;
        }

        return resultMetadata;
    }

    private static ToolResult CreateFailure(
        ToolCall toolCall,
        string error,
        ToolExecutionFailureKind failureKind,
        string code)
    {
        return new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            false,
            string.Empty,
            error,
            FailureKind: failureKind,
            Code: code);
    }

    private static string BuildIncompleteOutput(AgentRunResult result)
    {
        if (result.PendingApproval is not null)
        {
            return $"Delegated agent is waiting for approval '{result.PendingApproval.ApprovalId}'.";
        }

        return result.AssistantMessage?.GetPrimaryText() ?? string.Empty;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    private sealed record AgentToolArguments(
        string Input,
        string? ThreadId);
}

public sealed record AgentAsToolExecutorOptions(
    string InputArgumentName = AgentAsToolExecutor.DefaultInputArgumentName,
    string ThreadIdArgumentName = AgentAsToolExecutor.DefaultThreadIdArgumentName,
    bool UseParentSession = false,
    string? SessionId = null,
    string SessionIdPrefix = "agent-tool",
    int MaxOutputChars = AgentAsToolExecutor.DefaultMaxOutputChars,
    bool RejectSelfDelegation = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

public static class AgentAsToolMetadataKeys
{
    public const string ParentSessionId = "agentTool.parentSessionId";
    public const string ParentThreadId = "agentTool.parentThreadId";
    public const string ParentAgentId = "agentTool.parentAgentId";
    public const string ParentToolId = "agentTool.parentToolId";
    public const string ParentCallId = "agentTool.parentCallId";
    public const string DelegatedAgentId = "agentTool.delegatedAgentId";
    public const string DelegatedAgentName = "agentTool.delegatedAgentName";
    public const string DelegatedSessionId = "agentTool.delegatedSessionId";
    public const string RequestedDelegatedThreadId = "agentTool.requestedDelegatedThreadId";
    public const string DelegatedThreadId = "agentTool.delegatedThreadId";
    public const string DelegatedCompleted = "agentTool.delegatedCompleted";
    public const string DelegatedToolResultCount = "agentTool.delegatedToolResultCount";
    public const string DelegatedCheckpointId = "agentTool.delegatedCheckpointId";
    public const string DelegatedPendingApprovalId = "agentTool.delegatedPendingApprovalId";
    public const string InputArgumentName = "agentTool.inputArgumentName";
    public const string ThreadIdArgumentName = "agentTool.threadIdArgumentName";
}

public static class AgentAsToolResultCodes
{
    public const string DelegationIncomplete = "agent.tool.delegation.incomplete";
    public const string DelegationPendingApproval = "agent.tool.delegation.pendingApproval";
    public const string SelfDelegationRejected = "agent.tool.delegation.selfRejected";
}
