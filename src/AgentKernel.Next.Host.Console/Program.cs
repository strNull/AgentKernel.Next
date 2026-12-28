using System.Text;
using System.Text.Json;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.FileSystem;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Skills;
using AgentKernel.Next.Tools.PowerShell;
using Microsoft.Extensions.Logging;

Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

string baseDirectory = AppContext.BaseDirectory;
string storeDirectory = Environment.GetEnvironmentVariable("AGENTKERNEL_STORE_DIR")
    ?? Path.Combine(baseDirectory, ".agentkernel-next");
string skillsDirectory = Environment.GetEnvironmentVariable("AGENTKERNEL_SKILLS_DIR")
    ?? Path.Combine(baseDirectory, "skills");

using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
{
    builder
        .SetMinimumLevel(LogLevel.Debug)
        .AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
});

ILogger hostLogger = loggerFactory.CreateLogger("AgentKernel.Next.Host.Console");
hostLogger.LogInformation("Console host starting. StoreDirectory={StoreDirectory}, SkillsDirectory={SkillsDirectory}", storeDirectory, skillsDirectory);

IModelClient modelClient = CreateModelClient(loggerFactory, args.Contains("--live", StringComparer.Ordinal));
FileSystemSkillRegistry skillRegistry = new(skillsDirectory);
PowerShellToolExecutor toolExecutor = new(loggerFactory.CreateLogger<PowerShellToolExecutor>());
await using global::AgentKernel.Next.Core.AgentKernel kernel = await AgentKernelBuilder.Create()
    .WithLoggerFactory(loggerFactory)
    .WithFileSystemRuntimeStore(storeDirectory, loggerFactory.CreateLogger<FileSystemAgentStore>())
    .WithModelClient(modelClient)
    .WithSkillRegistry(skillRegistry)
    .AddCapabilityPack(PowerShellCapabilityPack.CreateDefault(), toolExecutor)
    .BuildAsync();

AgentProfile agent = new(
    "agent-next-console",
    "AgentKernel Next",
    """
    You are AgentKernel Next, an industrial desktop agent kernel assistant.
    Answer in concise Chinese by default.
    Use tools for file system, process, and PowerShell tasks when needed.
    For risky operations, the kernel will request approval before execution.
    """,
    new AgentExecutionPolicy(AllowToolCalls: args.Contains("--enable-tools", StringComparer.Ordinal)));

string sessionId = Environment.GetEnvironmentVariable("AGENTKERNEL_SESSION_ID")
    ?? $"console-{Environment.UserName}";
string? threadId = null;

Console.WriteLine("AgentKernel.Next console host");
Console.WriteLine($"Store: {storeDirectory}");
Console.WriteLine($"Model: {modelClient.GetType().Name}");
Console.WriteLine("Commands: /exit, /approve, /reject. Tools require --enable-tools. Online requests require --live.");
Console.WriteLine();

ApprovalRequest? pendingApproval = null;
Progress<OrchestrationEvent> progress = new(@event =>
{
    Console.ForegroundColor = ConsoleColor.DarkGray;
    Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {@event.EventType}: {@event.Message}");
    Console.ResetColor();
});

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

    if (pendingApproval is not null &&
        (input.Equals("/approve", StringComparison.OrdinalIgnoreCase) ||
         input.Equals("/reject", StringComparison.OrdinalIgnoreCase)))
    {
        ApprovalDecisionKind decision = input.Equals("/approve", StringComparison.OrdinalIgnoreCase)
            ? ApprovalDecisionKind.Approved
            : ApprovalDecisionKind.Rejected;

        AgentRunResult resumed = await kernel.ResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                sessionId,
                pendingApproval.Thread.ThreadId,
                pendingApproval.ApprovalId,
                decision,
                Comment: $"Console user selected {decision}."),
            progress);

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

    AgentRunResult result = await kernel.RunAsync(
        agent,
        new AgentRunRequest(
            sessionId,
            MultimodalMessageFactory.Text(MessageRole.User, input),
            threadId),
        progress);

    pendingApproval = result.PendingApproval;
    threadId = result.Thread.ThreadId;
    PrintResult(result);
}

static IModelClient CreateModelClient(ILoggerFactory loggerFactory, bool live)
{
    if (!live) return new LocalDebugModelClient(loggerFactory.CreateLogger<LocalDebugModelClient>());
    string? apiKey = Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_API_KEY");
    string? model = Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_NAME");
    if (!string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(model))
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

static void PrintResult(AgentRunResult result)
{
    if (result.AssistantMessage is not null)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(result.AssistantMessage.GetPrimaryText());
        Console.ResetColor();
    }

    foreach (ToolResult toolResult in result.ToolResults)
    {
        Console.ForegroundColor = toolResult.Success ? ConsoleColor.DarkGreen : ConsoleColor.Red;
        Console.WriteLine($"Tool {toolResult.ToolId}: {(toolResult.Success ? "success" : "failed")}");
        Console.WriteLine(toolResult.Success ? toolResult.Output : toolResult.Error);
        Console.ResetColor();
    }

    if (result.PendingApproval is not null)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine();
        Console.WriteLine($"Approval required: {result.PendingApproval.Title}");
        Console.WriteLine(result.PendingApproval.Description);
        Console.WriteLine("Type /approve or /reject.");
        Console.ResetColor();
    }
}

internal sealed class LocalDebugModelClient : IModelClient
{
    private readonly ILogger<LocalDebugModelClient> _logger;

    public LocalDebugModelClient(ILogger<LocalDebugModelClient> logger)
    {
        _logger = logger;
    }

    public Task<ModelCompletionResponse> CompleteAsync(
        ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Local debug model invoked. SessionId={SessionId}, ThreadId={ThreadId}, Iteration={Iteration}, MessageCount={MessageCount}",
            request.Session.SessionId,
            request.Thread.ThreadId,
            request.Iteration,
            request.Messages.Count);

        MultimodalMessage? lastToolMessage = request.Messages.Reverse().TakeWhile(m => m.Role != MessageRole.User).FirstOrDefault(m => m.Role == MessageRole.Tool);
        if (lastToolMessage is not null && request.Iteration > 0)
        {
            _logger.LogInformation("Local debug model is returning final answer from latest tool result.");
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(
                    MessageRole.Assistant,
                    $"工具执行结果已返回：{lastToolMessage.GetPrimaryText()}"),
                Array.Empty<ToolCall>()));
        }

        string userText = request.Messages.LastOrDefault(message => message.Role == MessageRole.User)?.GetPrimaryText()
            ?? string.Empty;

        if (userText.StartsWith("ps:", StringComparison.OrdinalIgnoreCase))
        {
            string command = userText[3..].Trim();
            _logger.LogInformation("Local debug model planned PowerShell execution.");
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "我会通过 PowerShell 执行这条命令。"),
                new[]
                {
                    new ToolCall(
                        Guid.NewGuid().ToString("N"),
                        PowerShellToolIds.ExecutePowerShell,
                        JsonSerializer.Serialize(new { command }))
                }));
        }

        if (userText.Contains("当前目录", StringComparison.OrdinalIgnoreCase) ||
            userText.Contains("current directory", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Local debug model planned file system listing.");
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "我先查看当前目录。"),
                new[]
                {
                    new ToolCall(
                        Guid.NewGuid().ToString("N"),
                        PowerShellToolIds.ListFileSystem,
                        JsonSerializer.Serialize(new { path = Environment.CurrentDirectory }))
                }));
        }

        _logger.LogInformation("Local debug model returned fallback assistant message.");
        return Task.FromResult(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(
                MessageRole.Assistant,
                "本地调试模型已启动。配置 AGENTKERNEL_MODEL_ENDPOINT、AGENTKERNEL_MODEL_API_KEY 和 AGENTKERNEL_MODEL_NAME 后，使用 --live 切换到真实模型，可能产生费用。"),
            Array.Empty<ToolCall>()));
    }
}
