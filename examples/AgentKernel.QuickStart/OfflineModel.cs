using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

// 教学替身。只模拟模型的选择和回答，不调用执行器，也不接触数据库或测试文件。
sealed class OfflineModel : IStreamingModelClient, IModelClientCapabilityProvider
{
    private const string Greeting = "你好，我是离线教学向导。";
    public ModelClientCapabilities Capabilities { get; } =
        new("Offline", "script", SupportsStreaming: true, SupportsToolCalling: true);

    public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Plan(request));
    }

    private static ModelCompletionResponse Plan(ModelCompletionRequest request)
    {
        // 同一线程重新请求时，上一条拒绝的回填不能充当本轮结果。
        var turn = request.Messages.Reverse().TakeWhile(m => m.Role != MessageRole.User).Reverse().ToArray();
        var tools = turn.Where(m => m.Role == MessageRole.Tool).ToArray();
        string[] values = tools.Select(m => m.GetPrimaryText()).ToArray();
        if (tools.Length > 0)
        {
            var calls = turn.SelectMany(m => m.ToolCalls ?? []);
            if (!calls.Select(c => c.CallId).SequenceEqual(tools.Select(t => t.ToolCallId)))
                throw new InvalidOperationException("工具请求与回填标识不匹配。");
            Console.WriteLine($"回填 > {tools[^1].Name} [{tools[^1].ToolCallId}] {values[^1]}");
        }

        if (request.Agent.AgentId == "guide") return Say(Greeting);
        if (request.Agent.AgentId == "writer")
            return tools.Length == 0 ? Call("save_note", new { })
                : Say(values[0] == SaveNote.Note ? $"写入结果为 {values[0]}。" : "未确认写入。");

        if (values.Any(text => !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
            return Say("未收到有效整数分，停止统计。");
        string question = request.Messages.Last(m => m.Role == MessageRole.User).GetPrimaryText();
        if (tools.Length == 0) return Call("read_sales", new { branch = "east" });
        if (!question.Contains("west")) return Say($"东店销售额为 {values[0]} 分。");
        if (tools.Length == 1) return Call("read_sales", new { branch = "west" });
        if (tools.Length == 2)
            return Call("add_cents", new
            {
                east = int.Parse(values[0], CultureInfo.InvariantCulture),
                west = int.Parse(values[1], CultureInfo.InvariantCulture)
            });
        return Say($"门店简报 · 东店 {values[0]} 分，西店 {values[1]} 分，合计 {values[2]} 分。");
    }

    private static ModelCompletionResponse Say(string text) =>
        new(MultimodalMessageFactory.Text(MessageRole.Assistant, text), []);

    private static ModelCompletionResponse Call(string name, object args)
    {
        var call = new ToolCall(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));
        Console.WriteLine($"模型脚本 > {call.ToolId} [{call.CallId}] {call.ArgumentsJson}");
        return new ModelCompletionResponse(MultimodalMessageFactory.Text(MessageRole.Assistant, "请调用工具。"), [call]);
    }

    public async IAsyncEnumerable<AgentStreamEvent> CompleteStreamingAsync(ModelCompletionRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // 相同线程编号不能证明之前的回复进入了本次模型请求。
        if (request.Agent.AgentId == "guide" && !request.Messages.Any(m =>
                m.Role == MessageRole.Assistant && m.GetPrimaryText() == Greeting))
            throw new InvalidOperationException("第二轮模型请求缺少首轮回复。");

        foreach (string text in new[] { "你好，", "我是", "离线向导！" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new AgentStreamEvent(Guid.NewGuid().ToString("N"), AgentStreamEventKind.ModelToken,
                DateTimeOffset.UtcNow, request.Session.SessionId, request.Thread.ThreadId, request.Agent.AgentId, text);
            await Task.Yield();
        }

        yield return new AgentStreamEvent(Guid.NewGuid().ToString("N"), AgentStreamEventKind.Diagnostic,
            DateTimeOffset.UtcNow, request.Session.SessionId, request.Thread.ThreadId, request.Agent.AgentId,
            Metadata: new Dictionary<string, string>
            {
                [AgentStreamMetadataKeys.StreamDone] = "true", [AgentStreamMetadataKeys.FinishReason] = "stop"
            });
    }
}
