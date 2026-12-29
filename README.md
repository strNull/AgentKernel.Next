# AgentKernel.Next

[![Windows .NET 10](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml)

**支持工具执行、人工审批、状态持久化和任务恢复的 .NET Agent 运行时。** [English](README.en.md) · [五课教程](examples/AgentKernel.QuickStart/README.md) · [架构和 API](docs/guide.md)

我们在 Windows 应用中通过 AgentKernel.Next 调用过真实大模型。

假设模型请求写一份便签。你希望用户可以先拒绝，关掉应用，改天再决定是否批准一次新请求。宿主管理身份、目录和决定。运行时保存对话、待审批的工具调用及检查点，重开时核对权限，把执行结果或拒绝原因交还模型。

**v0.1.0-rc.1 · 首个公开源码预览版** · [MIT](LICENSE) · 作者 [大司农](https://github.com/strNull)

## 核心功能

- 在同一线程中流式回答、追问并保留上下文。
- 注册工具，按策略决定是否执行，将每次调用的结果交回模型，继续下一步。
- 用 SQLite 保存待审批的调用和检查点。进程重启后可以恢复审批，执行前重新核对权限。

## 五分钟快速入门

从解压后的完整源码根目录执行。需要稳定版 .NET 10 x64 SDK、可写目录和首次访问 NuGet.org 的网络。运行时无需密钥。Windows x64 实测首次空缓存还原、编译和五课合计约 18 秒，不含 SDK 安装。耗时随网络和机器而变。

先用 `dotnet --list-sdks` 和 `dotnet --version` 确认当前目录选中 10.0.x。缺少 SDK 时见[安装与排错](docs/support.md)。临时下载脚本会执行整套验收。

~~~powershell
dotnet restore examples/AgentKernel.QuickStart -m:1 --configfile NuGet.Config --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-restore -p:BuildInParallel=false
~~~

1. 第一课检查同一线程中的流式追问。第二、三课读取两份示例日报并计算 **1255 + 2730 = 3985 分**。
2. 第四课拒绝后写入 0 次，再次申请并批准后写入 1 次。第五课由两个子进程暂停和恢复同一审批。默认由脚本模拟模型与人的决定，工具、文件读写和 SQLite 存储真实执行。
3. 要自己做决定，在同一个构建目录执行 `dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- pause`。将末尾的 `pause` 依次换成 `resume reject`、`pause`、`resume approve`。核对审批编号、不同 PID 和实际便签。状态在输出目录的 `.quickstart` 中。

## 最小接入与执行过程

[独立控制台示例](eng/consumer/Program.cs) 用本地 IModelClient 返回 Pong，不启用工具。[项目模板](eng/consumer/Consumer.csproj.in) 按兄弟目录引用源码。确认源码根目录名为 `AgentKernel.Next`（解压名带后缀时先重命名），同级 `Consumer` 目录尚不存在。请逐行运行，若有报错立即停止。

~~~powershell
New-Item -ItemType Directory -Path ../Consumer -ErrorAction Stop
Copy-Item ./eng/consumer/Program.cs ../Consumer/
Copy-Item ./eng/consumer/Consumer.csproj.in ../Consumer/Consumer.csproj
dotnet restore ../Consumer/Consumer.csproj --configfile NuGet.Config
dotnet run --project ../Consumer -c Release --no-restore
~~~

## 运行时架构

~~~mermaid
flowchart TD
    A["Host · AgentProfile"] --> B["AgentKernel"]
    B --> C["DefaultAgentWorkflowRuntime"]
    C --> D["Context + IModelClient"]
    D -->|Tool call| E{"Policy"}
    E -->|Allow| F["IToolExecutor"]
    E -->|Ask| G["SQLite · Checkpoint"]
    G -->|Host resumes| E
    E -->|Reject| H["Tool result"]
    F --> H
    H --> D
    D -->|Final message| A
~~~

## 在自己的应用里接入模型

在仓库根目录执行命令，创建同级应用。以下代码只开放文字对话，真实请求可能计费。无需外部服务的实现见 [OfflineModel](examples/AgentKernel.QuickStart/OfflineModel.cs)。

~~~powershell
dotnet new console -n MyApp -o ../MyApp --framework net10.0 --no-restore
dotnet add ../MyApp/MyApp.csproj reference src/AgentKernel.Next.Core/AgentKernel.Next.Core.csproj
dotnet add ../MyApp/MyApp.csproj reference src/AgentKernel.Next.Infrastructure.Sqlite/AgentKernel.Next.Infrastructure.Sqlite.csproj
dotnet add ../MyApp/MyApp.csproj reference src/AgentKernel.Next.Providers.OpenAICompatible/AgentKernel.Next.Providers.OpenAICompatible.csproj
~~~

用下方代码替换 MyApp 的 Program.cs。在新的独立目录运行。通过受信任的凭据管理方式向进程注入 `AGENTKERNEL_MODEL_ENDPOINT`、`AGENTKERNEL_MODEL_NAME`、`AGENTKERNEL_MODEL_API_KEY`。端点为供应商完整的 HTTPS Chat Completions 地址。发送前核对地址、隐私和预算。当前目录会生成 example.sqlite。

~~~csharp
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.Sqlite;
using AgentKernel.Next.Providers.OpenAICompatible;

static string Required(string name) =>
    Environment.GetEnvironmentVariable("AGENTKERNEL_MODEL_" + name) is { } v && !string.IsNullOrWhiteSpace(v)
        ? v : throw new InvalidOperationException($"Missing {name}");
var endpoint = new Uri(Required("ENDPOINT"), UriKind.Absolute);
if (endpoint.Scheme != "https" || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
    throw new InvalidOperationException("Use a trusted HTTPS Chat Completions URL without embedded credentials.");
using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var options = new OpenAiCompatibleModelOptions(endpoint, Required("NAME"), Required("API_KEY"));
await using var kernel = await AgentKernelBuilder.Create()
    .WithModelClient(new OpenAiCompatibleModelClient(options, http))
    .WithSqliteRuntimeStore(Path.Combine(Environment.CurrentDirectory, "example.sqlite"))
    .WithToolExecutor(new ToolExecutorRouter(new Dictionary<string, IToolExecutor>()))
    .BuildAsync();
var agent = AgentProfile.CreateBasic("guide", "Guide", "Answer briefly.",
    new AgentExecutionPolicy(AllowToolCalls: false));
var result = await kernel.RunAsync(agent, new AgentHostTurnInput(Guid.NewGuid().ToString("N"), "Hello!"));
if (!result.IsCompleted || result.PendingApproval != null ||
    result.AssistantMessage?.GetPrimaryText() is not string answer || string.IsNullOrWhiteSpace(answer))
    throw new InvalidOperationException($"No final text. Status {result.Thread.Status}");
Console.WriteLine(answer);
~~~

先运行 `dotnet restore ../MyApp/MyApp.csproj --configfile NuGet.Config` 和 `dotnet build ../MyApp -m:1 --no-restore`。只有允许发送数据及计费后才运行 `dotnet run --project ../MyApp --no-build`。需要流式或工具接入时，按[真实模式说明](examples/AgentKernel.QuickStart/README.md)选择 `hello --live` 或 `tool --live`。

## 从问答到工具执行

| 目的 | 入口和核验 |
|---|---|
| 继续对话 | 同一 SessionId 传入上轮 ThreadId。流式预览使用 RunStreamingAsync 和 IAgentStreamSink。确认终态后展示最终结果 |
| 暴露工具 | StaticToolCatalog 提供定义，AddToolExecutor 提供实现。用相同的 ToolId 配对，检查 CapabilityPackWarnings。空 AllowedToolIds 表示不限。禁用调用应显式设置 AllowToolCalls 为 false |
| 判断业务成功 | IsCompleted 只表示本轮结束。工具可能返回 Unsupported。核对 ToolResults 的 CallId、Success、FailureKind 和目标实际内容，必要时主动读回 |
| 等待人决定 | 检查 PendingApproval、Checkpoint，按原身份核实目标与权限，再用 TryResumeApprovalAsync。拒绝后重发需要新的审批编号 |
| 重启与异常 | 恢复同一存储和身份。回执不明先查目标，避免重复副作用。单机审批恢复不保证任意外部动作恰好一次 |

## 构建与测试

~~~powershell
dotnet restore AgentKernel.Next.sln -m:1 --configfile NuGet.Config
dotnet build AgentKernel.Next.sln -c Release --no-restore -m:1
dotnet test tests/AgentKernel.Next.Core.Tests -c Release --no-build
~~~

要执行完整验收，在独立的 Windows x64 环境用 PowerShell 7.2+ 执行下列命令。需要 Git、.NET 10 SDK 及其 ASP.NET Core 运行时。可追加 `-DownloadSdk` 从微软下载固定版本并校验，在临时目录展开。详见[复验说明](docs/support.md)。

~~~powershell
pwsh -NoProfile -File ./eng/Verify-Release.ps1
~~~

Windows x64 使用 SDK 10.0.405 和运行时 10.0.16 完成两轮空缓存还原与五课。Release 全量 2863 项、Debug 核心 384 项全部通过，均无跳过。独立应用返回 Pong。

## 已知限制与维护策略

本次发布验收使用模拟模型，仅覆盖 Windows x64。长期托管、复杂恢复和记忆策略属于实验范围。宿主需承担权限边界及外部副作用核对。运行旧宿主前先读[隔离要求](SECURITY.md)。

功能冻结，有限维护。仅考虑影响可用性、正确性和安全边界的修复。本版只提供源码，不发布 NuGet 包或编译好的程序。

Copyright (c) 2026 大司农。第三方组件保留各自的许可和署名。

[发布说明](RELEASE-NOTES.md) · [变更](CHANGELOG.md) · [贡献](CONTRIBUTING.md) · [安全](SECURITY.md) · [依赖](THIRD-PARTY.md) · [MIT 许可证](LICENSE)
