using System.Globalization;
using System.Text.RegularExpressions;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.Sqlite;

static class Lessons
{
    // 一次普通调用，再沿用 ThreadId 追问。流式片段只作预览，以最终状态确认完成。
    public static async Task HelloAsync(IModelClient model, string data)
    {
        Console.WriteLine("\n1 · Hello Agent");
        await using var kernel = await AgentKernelBuilder.Create()
            .WithModelClient(model)
            .WithSqliteRuntimeStore(Path.Combine(data, "hello.sqlite"))
            // 当前 Builder 要求显式指定执行器。此处没有可用工具。
            .WithToolExecutor(new ToolExecutorRouter(new Dictionary<string, IToolExecutor>()))
            .BuildAsync();
        var agent = AgentProfile.CreateBasic("guide", "向导", "请用一句中文回答。");
        var first = await kernel.RunAsync(agent, new AgentHostTurnInput("hello", "你好，请介绍自己。"));
        Console.WriteLine(Answer(first));
        var sink = new ConsoleTokens();
        Console.Write("流式追问 > ");
        var reply = await kernel.RunStreamingAsync(agent,
            new AgentHostTurnInput("hello", "把刚才的介绍缩短成一句问候。", first.Thread.ThreadId), sink);
        Console.WriteLine();
        if (sink.Count == 0 || reply.Thread.ThreadId != first.Thread.ThreadId)
            throw new InvalidOperationException("未收到同一线程的流式片段。");
        Console.WriteLine($"已完成，{sink.Count} 个片段。最终回复 > {Answer(reply)}");
    }

    // ToolDefinition 告诉模型能做什么。AddToolExecutor 绑定真正执行它的 C# 对象。
    public static async Task SalesAsync(IModelClient model, string data, bool total)
    {
        Console.WriteLine(total ? "\n3 · 两份资料与一次计算" : "\n2 · 注册并调用自定义工具");
        var reader = new ReadSales();
        var builder = AgentKernelBuilder.Create()
            .WithModelClient(model)
            .WithSqliteRuntimeStore(Path.Combine(data, "sales.sqlite"))
            .AddToolExecutor(ReadSales.Definition.ToolId, reader);
        if (total)
            builder.AddToolExecutor(AddCents.Definition.ToolId, new AddCents());
        await using var kernel = await builder.WithToolCatalog(new StaticToolCatalog(total
            ? [ReadSales.Definition, AddCents.Definition] : [ReadSales.Definition])).BuildAsync();

        var agent = AgentProfile.CreateBasic("analyst", "统计员", "用工具查询日报。只按工具结果回答，以分为单位。");
        string question = total ? "请分别查 east 和 west，计算两店合计并给出简报。" : "east 店的销售额是多少分？请先查询日报。";
        Console.WriteLine($"用户 > {question}");
        var result = await kernel.RunAsync(agent, new AgentHostTurnInput(total ? "loop" : "tool", question));
        string answer = Answer(result);
        Console.WriteLine($"回复 > {answer}");
        string[] expected = total ? ["read_sales", "read_sales", "add_cents"] : ["read_sales"];
        string[] branches = total ? ["east", "west"] : ["east"];
        if (!reader.Branches.SequenceEqual(branches) ||
            !result.ToolResults.Select(t => t.ToolId).SequenceEqual(expected) ||
            result.ToolResults.Any(t => !t.Success) ||
            !Regex.IsMatch(answer, $@"(?<![\d.-]){Regex.Escape(result.ToolResults[^1].Output)}(?![\d.])"))
            throw new InvalidOperationException("工具调用或最终金额未通过校验。");
        if (total)
        {
            var amounts = result.ToolResults.Select(t => long.Parse(t.Output, CultureInfo.InvariantCulture)).ToArray();
            if (amounts[0] + amounts[1] != amounts[2])
                throw new InvalidOperationException("两笔读数与求和结果不符。");
        }
    }

    static string Answer(AgentRunResult result)
    {
        string? answer = result.AssistantMessage?.GetPrimaryText();
        if (!result.IsCompleted || result.PendingApproval != null || string.IsNullOrWhiteSpace(answer))
            throw new InvalidOperationException($"未收到完整文本，线程状态 {result.Thread.Status}。");
        return answer;
    }
}

sealed class ConsoleTokens : IAgentStreamSink
{
    public int Count { get; private set; }
    public Task PublishAsync(AgentStreamEvent item, CancellationToken cancellationToken = default)
    {
        if (item.Kind == AgentStreamEventKind.ModelToken && !string.IsNullOrEmpty(item.Text))
        {
            Count++;
            Console.Write(item.Text);
        }
        return Task.CompletedTask;
    }
}
