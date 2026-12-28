using System.Text;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.Sqlite;

static class ApprovalLesson
{
    public static async Task RunAsync(string data, string lesson, string? decision = null)
    {
        var writer = new SaveNote(data);
        var agent = AgentProfile.CreateBasic("writer", "记录员", "只在明确要求时申请写入样例。");
        await using var kernel = await AgentKernelBuilder.Create()
            .WithModelClient(new OfflineModel())
            .WithSqliteRuntimeStore(Path.Combine(data, lesson == "approval" ? "approval.sqlite" : "restart.sqlite"))
            .WithToolCatalog(new StaticToolCatalog([SaveNote.Definition]))
            .AddToolExecutor(SaveNote.Definition.ToolId, writer)
            .BuildAsync();

        // 重启后从数据库找待处理请求。不要重新提交原任务，更不能自行推测已经授权。
        var pending = await kernel.QueryApprovalsAsync(new ApprovalQuery(
            AgentId: agent.AgentId, State: ApprovalState.Pending));
        if (lesson == "resume")
        {
            if (pending.Count != 1) throw new InvalidOperationException("需要恰好一条待审批记录，请先执行 pause。");
            var saved = pending.Single();
            var checkpoint = await kernel.GetLatestCheckpointAsync(saved.Thread.ThreadId);
            var messages = await kernel.GetThreadMessagesAsync(saved.Thread.ThreadId);
            if (checkpoint?.Kind != WorkflowCheckpointKind.AwaitingApproval ||
                checkpoint.ApprovalId != saved.ApprovalId || !messages.Any(m => m.Role == MessageRole.User))
                throw new InvalidOperationException("无法核准原始会话或审批检查点。");
            Console.WriteLine($"重开 > {messages.Count} 条消息，检查点 {checkpoint.Kind}，审批 {saved.ApprovalId}");
            await ResolveAsync(saved, decision == "approve" ? ApprovalDecisionKind.Approved : ApprovalDecisionKind.Rejected);
            return;
        }

        if (pending.Count != 0) throw new InvalidOperationException("已有请求待处理。用 resume approve 或 resume reject 处理。");
        if (lesson == "approval") Console.WriteLine("\n4 · 脚本模拟用户先拒绝，再重新申请并批准");
        string session = Guid.NewGuid().ToString("N");
        var first = await RequestAsync(new AgentHostTurnInput(session, "请保存一份样例便签。"));
        if (lesson == "pause")
        {
            Console.WriteLine("已暂停。下次启动时使用 resume approve 或 resume reject。");
            return;
        }

        await ResolveAsync(first, ApprovalDecisionKind.Rejected);
        var next = await RequestAsync(new AgentHostTurnInput(session, "请重新申请保存。", first.Thread.ThreadId));
        if (first.ApprovalId == next.ApprovalId || first.Thread.ThreadId != next.Thread.ThreadId)
            throw new InvalidOperationException("同一线程必须产生新的审批。");
        await ResolveAsync(next, ApprovalDecisionKind.Approved);

        async Task<ApprovalRequest> RequestAsync(AgentHostTurnInput input)
        {
            var run = await kernel.RunAsync(agent, input);
            if (run.PendingApproval is not { } request || run.IsCompleted ||
                run.Checkpoint?.Kind != WorkflowCheckpointKind.AwaitingApproval ||
                writer.Attempts != 0 || File.Exists(writer.PathFor(input.SessionId)))
                throw new InvalidOperationException("未在实际写入前暂停。");
            Console.WriteLine($"待审批 > {request.ApprovalId}  目标 {writer.PathFor(input.SessionId)}  内容 {SaveNote.Note}");
            return request;
        }

        async Task ResolveAsync(ApprovalRequest request, ApprovalDecisionKind choice)
        {
            string path = writer.PathFor(request.Session.SessionId);
            if (request.ToolCall?.ToolId != SaveNote.Definition.ToolId || File.Exists(path))
                throw new InvalidOperationException("目标已存在或工具不符，停止并人工核对。");
            var input = new AgentHostApprovalResumeInput(request.Session.SessionId,
                request.Thread.ThreadId, request.ApprovalId, choice);
            var resumed = await kernel.TryResumeApprovalAsync(agent, input);
            var resolved = await kernel.GetApprovalResolutionAsync(request.ApprovalId);
            if (resolved?.Decision != choice || resumed.Result is not { IsCompleted: true, PendingApproval: null } result)
                throw new InvalidOperationException("审批恢复未完成。请核对状态，切勿盲目重试。");

            if (choice == ApprovalDecisionKind.Rejected)
            {
                if (writer.Attempts != 0 || result.ToolResults.Count != 0 || File.Exists(path))
                    throw new InvalidOperationException("拒绝后发生了写入。");
                Console.WriteLine("Rejected > 执行 0 次，目标文件不存在。");
                return;
            }

            if (writer.Attempts != 1 || !result.ToolResults.Single().Success ||
                result.ToolResults.Single().CallId != request.ToolCall.CallId ||
                await File.ReadAllTextAsync(path) != SaveNote.Note)
                throw new InvalidOperationException("无法证实恰好一次样例写入。");
            Console.WriteLine($"Approved > 执行 1 次，读回一致。{result.AssistantMessage?.GetPrimaryText()}");
        }
    }
}

sealed class SaveNote(string data) : IToolExecutor
{
    public const string Note = "sample checked";
    public static readonly ToolDefinition Definition = new("save_note", "保存便签",
        "在本次练习目录创建固定内容的样例便签。", ToolRiskLevel.High, RequiresConfirmation: true,
        ParametersJsonSchema: """{"type":"object","properties":{},"additionalProperties":false}""",
        SideEffectKind: ToolSideEffectKind.Modify);
    public int Attempts { get; private set; }
    public string PathFor(string session) => Path.Combine(data, $"note-{Guid.ParseExact(session, "N"):N}.txt");

    public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        Attempts++;
        await using var file = new FileStream(PathFor(context.Session.SessionId), FileMode.CreateNew, FileAccess.Write);
        await file.WriteAsync(Encoding.UTF8.GetBytes(Note), cancellationToken);
        return new ToolResult(call.CallId, call.ToolId, true, Note);
    }
}
