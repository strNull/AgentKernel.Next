using System.Globalization;
using System.Text.Json;
using AgentKernel.Next.Abstractions;

// 参数只允许店铺编号。工具端再做一次映射，模型不能传入文件路径。
sealed class ReadSales : IToolExecutor
{
    public List<string> Branches { get; } = [];
    public static readonly ToolDefinition Definition = new("read_sales", "查询门店",
        "读取 east 或 west 门店当日销售额，返回整数分。", ToolRiskLevel.Low,
        ParametersJsonSchema: """
            {
              "type": "object", "additionalProperties": false,
              "properties": { "branch": { "type": "string", "enum": ["east", "west"] } },
              "required": ["branch"]
            }
            """, SideEffectKind: ToolSideEffectKind.Read);

    public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        using var args = JsonDocument.Parse(call.ArgumentsJson);
        string? branch = args.RootElement.GetProperty("branch").GetString();
        if (branch is not ("east" or "west"))
            return new ToolResult(call.CallId, call.ToolId, false, "", "未知门店。",
                FailureKind: ToolExecutionFailureKind.InvalidArguments);

        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", branch + ".txt");
        string text = await File.ReadAllTextAsync(path, cancellationToken);
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int cents))
            return new ToolResult(call.CallId, call.ToolId, false, "", "样例金额必须为非负的 Int32 整数分。");
        Branches.Add(branch);
        Console.WriteLine($"执行 > {call.ToolId}({branch}) = {cents}");
        return new ToolResult(call.CallId, call.ToolId, true, cents.ToString(CultureInfo.InvariantCulture));
    }
}

sealed class AddCents : IToolExecutor
{
    public static readonly ToolDefinition Definition = new("add_cents", "求和",
        "按整数分求和。", ToolRiskLevel.Low, ParametersJsonSchema: """
            {
              "type": "object", "additionalProperties": false,
              "properties": { "east": { "type": "integer" }, "west": { "type": "integer" } },
              "required": ["east", "west"]
            }
            """, SideEffectKind: ToolSideEffectKind.Read);

    public Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var args = JsonDocument.Parse(call.ArgumentsJson);
        int east = args.RootElement.GetProperty("east").GetInt32();
        int west = args.RootElement.GetProperty("west").GetInt32();
        long total = (long)east + west;
        Console.WriteLine($"执行 > {call.ToolId}({east}, {west}) = {total}");
        return Task.FromResult(new ToolResult(call.CallId, call.ToolId, true, total.ToString(CultureInfo.InvariantCulture)));
    }
}
