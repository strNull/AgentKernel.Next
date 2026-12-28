using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.Sqlite;
using AgentKernel.Next.Providers.OpenAICompatible;
using Microsoft.Extensions.Logging;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
{
    builder
        .SetMinimumLevel(LogLevel.Information)
        .AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
});

string dataDirectory = Environment.GetEnvironmentVariable("AGENTKERNEL_DEMO_DATA_DIR")
    ?? Path.Combine(AppContext.BaseDirectory, ".agentkernel-demo");
Directory.CreateDirectory(dataDirectory);

string databasePath = Path.Combine(dataDirectory, "agentkernel-demo.sqlite");
string notePath = Path.Combine(dataDirectory, "approved-notes.txt");

IModelClient modelClient = CreateModelClient(loggerFactory, args.Contains("--live", StringComparer.Ordinal));
StaticToolCatalog toolCatalog = new(CreateToolDefinitions());

await using global::AgentKernel.Next.Core.AgentKernel kernel = await AgentKernelBuilder.Create()
    .WithModelClient(modelClient)
    .WithSqliteRuntimeStore(databasePath, loggerFactory.CreateLogger<SqliteAgentStore>())
    .WithToolCatalog(toolCatalog)
    .AddToolExecutor(DemoToolIds.GetUtcTime, new GetUtcTimeToolExecutor())
    .AddToolExecutor(DemoToolIds.AppendNote, new AppendNoteToolExecutor(notePath))
    .BuildAsync();

AgentProfile agent = AgentProfile.CreateBasic(
    "minimal-demo-agent",
    "Minimal Demo Agent",
    """
    You are a concise AgentKernel.Next demo assistant.
    Use demo.get_utc_time when the user asks for time.
    Use demo.append_note when the user asks you to remember, write, or record a note.
    Explain tool results briefly after they return.
    """,
    new AgentExecutionPolicy(MaxToolIterations: 6));

string sessionId = $"sample-{Environment.UserName}";
string? threadId = null;
ApprovalRequest? pendingApproval = null;

Console.WriteLine("AgentKernel.Next Minimal Demo");
Console.WriteLine($"Store: {databasePath}");
Console.WriteLine($"Notes: {notePath}");
Console.WriteLine($"Model: {modelClient.GetType().Name}");
Console.WriteLine("Commands: /stream <text>, /approve, /reject, /exit");
Console.WriteLine("Try: 现在几点？");
Console.WriteLine("Try: 帮我记录一条 note: AgentKernel demo works");
Console.WriteLine();

while (true)
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.Write("> ");
    Console.ResetColor();

    string? input = Console.ReadLine();
    if (input is null || input.Equals("/exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    if (string.IsNullOrWhiteSpace(input))
    {
        continue;
    }

    if (pendingApproval is not null && IsApprovalCommand(input, out ApprovalDecisionKind decision))
    {
        AgentRunResult resumed = await kernel.ResumeApprovalAsync(
            agent,
            new AgentHostApprovalResumeInput(
                sessionId,
                pendingApproval.Thread.ThreadId,
                pendingApproval.ApprovalId,
                decision,
                Comment: $"Demo user selected {decision}."));

        pendingApproval = resumed.PendingApproval;
        threadId = resumed.Thread.ThreadId;
        PrintResult(resumed);
        continue;
    }
    if (pendingApproval is not null)
    {
        Console.WriteLine("Resolve the pending request with /approve or /reject first.");
        continue;
    }

    if (input.StartsWith("/stream ", StringComparison.OrdinalIgnoreCase))
    {
        string streamText = input["/stream ".Length..].Trim();
        AgentRunResult streamed = await kernel.RunStreamingAsync(
            agent,
            new AgentHostTurnInput(sessionId, streamText, threadId),
            new ConsoleStreamSink());

        pendingApproval = streamed.PendingApproval;
        threadId = streamed.Thread.ThreadId;
        PrintResult(streamed);
        continue;
    }

    AgentRunResult result = await kernel.RunAsync(
        agent,
        new AgentHostTurnInput(sessionId, input, threadId));

    pendingApproval = result.PendingApproval;
    threadId = result.Thread.ThreadId;
    PrintResult(result);
}

static IModelClient CreateModelClient(ILoggerFactory loggerFactory, bool live)
{
    if (!live) return new ScriptedDemoModelClient();
    bool hasConfiguredProvider =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_NAME")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_API_KEY"));

    if (hasConfiguredProvider)
    {
        string? endpoint = Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_ENDPOINT");
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Set AGENTKERNEL_MODEL_ENDPOINT to the full HTTPS API URL or a loopback HTTP endpoint without credentials, query or fragment.");
        return new OpenAiCompatibleModelClient(
            OpenAiCompatibleModelOptions.FromEnvironment(),
            logger: loggerFactory.CreateLogger<OpenAiCompatibleModelClient>());
    }

    throw new InvalidOperationException("Explicit live mode requires a model and API key.");
}

static IReadOnlyList<ToolDefinition> CreateToolDefinitions()
{
    return new[]
    {
        new ToolDefinition(
            DemoToolIds.GetUtcTime,
            "Get UTC time",
            "Returns the current UTC time. Use this for time queries.",
            ToolRiskLevel.Low,
            ParametersJsonSchema: """
            {
              "type": "object",
              "properties": {}
            }
            """,
            SideEffectKind: ToolSideEffectKind.Read),
        new ToolDefinition(
            DemoToolIds.AppendNote,
            "Append approved note",
            "Appends a note to the demo note file after approval.",
            ToolRiskLevel.High,
            RequiresConfirmation: true,
            ParametersJsonSchema: """
            {
              "type": "object",
              "properties": {
                "text": { "type": "string", "description": "Note text to append." }
              },
              "required": ["text"]
            }
            """,
            SideEffectKind: ToolSideEffectKind.Modify)
    };
}

static bool IsApprovalCommand(string input, out ApprovalDecisionKind decision)
{
    if (input.Equals("/approve", StringComparison.OrdinalIgnoreCase))
    {
        decision = ApprovalDecisionKind.Approved;
        return true;
    }

    if (input.Equals("/reject", StringComparison.OrdinalIgnoreCase))
    {
        decision = ApprovalDecisionKind.Rejected;
        return true;
    }

    decision = ApprovalDecisionKind.Cancelled;
    return false;
}

static void PrintResult(AgentRunResult result)
{
    if (result.AssistantMessage is not null)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"assistant: {result.AssistantMessage.GetPrimaryText()}");
        Console.ResetColor();
    }

    foreach (ToolResult toolResult in result.ToolResults)
    {
        Console.ForegroundColor = toolResult.Success ? ConsoleColor.DarkGreen : ConsoleColor.Red;
        Console.WriteLine($"tool: {toolResult.ToolId} => {(toolResult.Success ? "success" : "failed")}");
        Console.WriteLine(toolResult.Success ? toolResult.Output : toolResult.Error);
        Console.ResetColor();
    }

    if (result.PendingApproval is not null)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine();
        Console.WriteLine($"approval: {result.PendingApproval.Title}");
        Console.WriteLine(result.PendingApproval.Description);
        Console.WriteLine("Type /approve or /reject.");
        Console.ResetColor();
    }

    Console.WriteLine();
}

internal static class DemoToolIds
{
    public const string GetUtcTime = "demo.get_utc_time";
    public const string AppendNote = "demo.append_note";
}

internal sealed class GetUtcTimeToolExecutor : IToolExecutor
{
    public Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        string output = DateTimeOffset.UtcNow.ToString("O");
        return Task.FromResult(new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            Success: true,
            Output: output));
    }
}

internal sealed class AppendNoteToolExecutor : IToolExecutor
{
    private readonly string _notePath;

    public AppendNoteToolExecutor(string notePath)
    {
        _notePath = notePath;
    }

    public async Task<ToolResult> ExecuteAsync(
        ToolCall toolCall,
        ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        string text = ReadStringArgument(toolCall.ArgumentsJson, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                Success: false,
                Output: string.Empty,
                Error: "The note text is required.",
                FailureKind: ToolExecutionFailureKind.InvalidArguments);
        }

        string line = $"{DateTimeOffset.UtcNow:O} [{context.Agent.AgentId}] {text}{Environment.NewLine}";
        await File.AppendAllTextAsync(_notePath, line, Encoding.UTF8, cancellationToken);

        return new ToolResult(
            toolCall.CallId,
            toolCall.ToolId,
            Success: true,
            Output: $"Note appended to {_notePath}");
    }

    private static string ReadStringArgument(string argumentsJson, string propertyName)
    {
        using JsonDocument document = JsonDocument.Parse(argumentsJson);
        return document.RootElement.TryGetProperty(propertyName, out JsonElement value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }
}

internal sealed class ConsoleStreamSink : IAgentStreamSink
{
    public Task PublishAsync(
        AgentStreamEvent @event,
        CancellationToken cancellationToken = default)
    {
        if (@event.Kind == AgentStreamEventKind.ModelToken && !string.IsNullOrEmpty(@event.Text))
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write(@event.Text);
            Console.ResetColor();
        }
        else if (@event.Kind == AgentStreamEventKind.OrchestrationEvent && !string.IsNullOrWhiteSpace(@event.Text))
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"event: {@event.Text}");
            Console.ResetColor();
        }

        return Task.CompletedTask;
    }
}

internal sealed class ScriptedDemoModelClient : IStreamingModelClient, IModelClientCapabilityProvider
{
    public ModelClientCapabilities Capabilities { get; } = new(
        "LocalScripted",
        "minimal-demo",
        SupportsStreaming: true,
        SupportsToolCalling: true);

    public Task<ModelCompletionResponse> CompleteAsync(
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        MultimodalMessage? lastToolMessage = request.Messages.Reverse().TakeWhile(m => m.Role != MessageRole.User).FirstOrDefault(m => m.Role == MessageRole.Tool);
        if (lastToolMessage is not null)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant,
                    $"工具结果已返回：{lastToolMessage.GetPrimaryText()}"),
                Array.Empty<ToolCall>()));
        }

        string userText = request.Messages.LastOrDefault(message => message.Role == MessageRole.User)?.GetPrimaryText()
            ?? string.Empty;

        if (ShouldAppendNote(userText))
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "我准备写入一条演示 note，需要先经过 Kernel 审批。"),
                new[]
                {
                    new ToolCall(
                        Guid.NewGuid().ToString("N"),
                        DemoToolIds.AppendNote,
                        JsonSerializer.Serialize(new { text = ExtractNoteText(userText) }),
                        "The user asked to record a note.")
                }));
        }

        if (ShouldGetTime(userText))
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "我先调用低风险时间工具。"),
                new[]
                {
                    new ToolCall(
                        Guid.NewGuid().ToString("N"),
                        DemoToolIds.GetUtcTime,
                        "{}",
                        "The user asked for the current time.")
                }));
        }

        return Task.FromResult(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                "这是离线脚本模型。你可以问“现在几点”，或说“帮我记录一条 note: ...”来触发工具和审批。"),
            Array.Empty<ToolCall>()));
    }

    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(
        ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string text = "这是 RunStreamingAsync 的流式输出示例。配置真实模型后，同一个入口会走 OpenAI-compatible streaming。";
        foreach (string token in text.Split(' '))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return CreateModelEvent(request, AgentStreamEventKind.ModelToken, token + " ");
            await Task.Delay(25, cancellationToken);
        }

        yield return CreateModelEvent(
            request,
            AgentStreamEventKind.Diagnostic,
            "done",
            new Dictionary<string, string>
            {
                [AgentStreamMetadataKeys.StreamDone] = "true",
                [AgentStreamMetadataKeys.FinishReason] = "stop"
            });
    }

    private static AgentStreamEvent CreateModelEvent(
        ModelCompletionRequest request,
        AgentStreamEventKind kind,
        string text,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentStreamEvent(
            Guid.NewGuid().ToString("N"),
            kind,
            DateTimeOffset.UtcNow,
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.Agent.AgentId,
            text,
            Metadata: metadata);
    }

    private static bool ShouldGetTime(string text)
    {
        return text.Contains("时间", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("几点", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("time", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldAppendNote(string text)
    {
        return text.Contains("note", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("记录", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("记住", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractNoteText(string text)
    {
        int index = text.IndexOf(':');
        if (index < 0)
        {
            index = text.IndexOf('：');
        }

        return index >= 0 && index + 1 < text.Length
            ? text[(index + 1)..].Trim()
            : text.Trim();
    }
}
