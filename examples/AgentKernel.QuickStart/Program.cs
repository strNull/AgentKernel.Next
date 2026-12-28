using System.Diagnostics;
using System.Reflection;
using System.Text;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;

Console.OutputEncoding = new UTF8Encoding(false);
Console.WriteLine($"Runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} Target={AppContext.TargetFrameworkName}");
const string usage = """
    hello | tool | loop | approval | pause | resume approve | resume reject
    默认运行全部离线示例。只有 hello --live 和 tool --live 访问真实模型，可能计费。
    """;
if (args is ["--help"] or ["-h"]) { Console.WriteLine(usage); return 0; }

bool live = args is ["hello" or "tool", "--live"];
string lesson = args.FirstOrDefault() ?? "all";
bool manual = lesson is "pause" or "resume";
// 默认演示以随机编号隔开两次子进程。手工执行 pause 与 resume 共用 manual。
string runId = manual ? "manual" : Guid.NewGuid().ToString("N");
if (args is (["pause", _] or ["resume", "approve", _]) && Guid.TryParseExact(args[^1], "N", out _))
    runId = args[^1];
else if (!live && args is not ([] or ["hello" or "tool" or "loop" or "approval" or "pause"]
    or ["resume", "approve" or "reject"]))
{
    Console.Error.WriteLine(usage);
    return 2;
}

string data = Path.Combine(AppContext.BaseDirectory, ".quickstart", runId);
Console.WriteLine(live ? "[真实模型] 配置通过后将发送请求，可能产生费用。" : "[离线] 脚本模拟模型，Kernel、工具和 SQLite 实际运行。");
Console.WriteLine($"PID {Environment.ProcessId}  数据目录 {data}");
try
{
    Directory.CreateDirectory(data);
    using var http = live ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) : null;
    IModelClient model = http == null ? new OfflineModel() : LiveModel(http);

    if (lesson is "hello" or "all")
        await Lessons.HelloAsync(model, data);
    if (lesson is "tool" or "all")
        await Lessons.SalesAsync(model, data, total: false);
    if (lesson is "loop" or "all")
        await Lessons.SalesAsync(model, data, total: true);
    if (lesson is "approval" or "all")
        await ApprovalLesson.RunAsync(data, "approval");
    if (manual)
        await ApprovalLesson.RunAsync(data, lesson, args.ElementAtOrDefault(1));
    if (lesson == "all")
    {
        Console.WriteLine("\n5 · 跨进程恢复。演示脚本在第二个进程明确批准样例写入。");
        await ChildAsync("pause", runId);
        await ChildAsync("resume", "approve", runId);
    }
    return 0;
}
catch (Exception error)
{
    // 不回显提供方的响应体、请求头或任何密钥。
    Console.Error.WriteLine(live
        ? $"真实模式未通过 ({error.GetType().Name})。检查 ENDPOINT、NAME、API_KEY、流式或工具能力及返回金额。"
        : $"离线示例中断 ({error.GetType().Name})：{error.Message}");
    return 1;
}

static IModelClient LiveModel(HttpClient http)
{
    static string Required(string suffix) =>
        Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_" + suffix) is string value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidOperationException("缺少模型配置。");
    var endpoint = new Uri(Required("ENDPOINT"), UriKind.Absolute);
    if (endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
        throw new InvalidOperationException("请设置不含凭据、查询参数或片段的 HTTPS Chat Completions 地址。");
    var options = new OpenAiCompatibleModelOptions(endpoint, Required("NAME"), Required("API_KEY"));
    return new OpenAiCompatibleModelClient(options, http);
}

static async Task ChildAsync(params string[] arguments)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (string argument in arguments) start.ArgumentList.Add(argument);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("启动子进程失败。");
    await child.WaitForExitAsync();
    if (child.ExitCode != 0) throw new InvalidOperationException($"子进程 {arguments[0]} 退出码 {child.ExitCode}。");
}
