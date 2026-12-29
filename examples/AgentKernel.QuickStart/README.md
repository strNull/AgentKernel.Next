# AgentKernel.QuickStart

从一次问答开始，逐步运行工具、核对回填、拒绝一次写入，再换进程恢复等待审批的任务。全程使用合成数据。

## 先跑一次

在仓库根目录执行下面的 PowerShell 命令。使用稳定 .NET 10 SDK，首次还原需访问 NuGet.org。目标框架和完整构建条件见[根说明](../../README.md)。保留同仓库的 src 和 Directory.Build.props。

~~~powershell
dotnet restore examples/AgentKernel.QuickStart -m:1 --configfile NuGet.Config --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-restore -p:BuildInParallel=false
~~~

运行过一次后，用 --no-build 执行单课。修改输入或源码后需重新构建。第一课若缺少前一轮助手回复，离线模型会明确报错。

**默认不需要密钥，也不会调用在线模型。** 模型选择由 [OfflineModel.cs](OfflineModel.cs) 的脚本模拟。运行时、工具、文件和 SQLite 都会实际工作。命令会自动模拟拒绝和批准，在编译输出目录下创建专用的 `.quickstart/<随机编号>`，其中包含两份内容均为 `sample checked` 的便签。最后两个子进程依次运行并退出。全部校验通过时退出码为 0。

若编辑了样例日报，执行以下命令重新构建再运行第三课。

~~~powershell
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-restore -p:BuildInParallel=false -- loop
~~~

首次构建后若只想看模型和工具，不想创建便签，可直接运行第三课。

```sh
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- loop
```

| 追加到 `--` 后的参数 | 要看什么 | 从哪里开始读 |
| --- | --- | --- |
| `hello` | 同一线程内先得到完整回答，再看到 3 个离线流式片段和最终回答 | [Lessons.HelloAsync](Lessons.cs) |
| `tool` | `read_sales` 查询东店，执行后将 1255 分回填给模型 | [Lessons.SalesAsync](Lessons.cs) 与 [ReadSales](SalesTools.cs) |
| `loop` | 分别查询两店，第三次调用按分求和，最终简报合计 3985 分 | [OfflineModel.Plan](OfflineModel.cs) 与 [AddCents](SalesTools.cs) |
| `approval` | 同线程首次拒绝、二次显式申请并批准。第一次执行 0 次，第二次执行 1 次 | [ApprovalLesson](ApprovalLesson.cs) |
| `pause` 和 `resume approve` | 前一进程退出，后一进程读回相同审批编号并处理 | [ApprovalLesson](ApprovalLesson.cs) 与 [进程入口](Program.cs) |

下面的课使用自带夹具。你改过数字后，应当用自己的数核对结果。

## 1 · 构建 Agent，保留对话上下文

先读 [Lessons.cs](Lessons.cs) 开头的 `HelloAsync`。使用 `AgentKernelBuilder.Create()` 接入 `IModelClient` 和 SQLite 路径。Builder 还要求一个执行器，纯对话时给它一个空路由表即可。`await using` 负责释放 Kernel。

```csharp
var agent = AgentProfile.CreateBasic("guide", "向导", "请用一句中文回答。");
var first = await kernel.RunAsync(agent, new AgentHostTurnInput("hello", "你好，请介绍自己。"));
var followUp = new AgentHostTurnInput("hello", "把介绍缩成一句。", first.Thread.ThreadId);
var reply = await kernel.RunStreamingAsync(agent, followUp, new ConsoleTokens());
```

`hello` 是会话标识。在同一会话复用 `ThreadId`，才能明确指定要接着哪条对话。流式接收器只显示 `ModelToken` 事件。等调用返回后检查 `IsCompleted`、`PendingApproval` 和 `AssistantMessage`，才可以拿到最终文本。模型脚本的问答和分片预先定义，不能据此评估真实模型的理解力。

## 2 · 给 Agent 一件可执行的工具

打开 [SalesTools.cs](SalesTools.cs)。`ReadSales.Definition` 给出名称、说明、参数 JSON Schema、风险与副作用类别。`branch` 只允许 `east` 或 `west`。执行器再次检查门店编号，从固定样例目录读取非负整数分。工具从不接受模型提供的路径。

[Lessons.SalesAsync](Lessons.cs) 用 `StaticToolCatalog` 声明工具，并用 `AddToolExecutor` 把同一个工具标识绑定到执行器。只注册描述时，没有代码替你读取文件。

观察输出中三行的顺序。第一行显示模型提出的工具名、调用编号和参数。下一行发生实际读取。回填行由下一次调用模型时的 `request.Messages` 产生，编号必须与第一行一致。`ToolResult` 需原样返回 `call.CallId` 和 `call.ToolId`。模型只有收到回填后才给出金额。真实模式中，是否选择工具由服务端模型决定，示例会检查工具是否执行。

## 3 · 看懂 Agent Loop

`loop` 仍只调用一次 `RunAsync`。模型脚本第一次请求东店，读到回填才请求西店。获得两笔金额后，它从回填构造 `add_cents` 的两个整数参数，第三次工具回填后形成报告。这是三个有先后关系的调用，示例不展示并行工具调度。

试着把 [east.txt](Fixtures/east.txt) 改成 `101`，把 [west.txt](Fixtures/west.txt) 改成 `4321`，再次运行 `loop`，不要加 `--no-build`。新简报应显示合计 4422 分。运行完整验收前请将两份日报恢复为 1255 和 2730 分，验收脚本会核对原始数值与合计。若只想改脚本，入口是 `OfflineModel.Plan`。模型脚本没有持有执行器或文件路径。示例同时检查调用顺序、返回状态、最终数字及求和结果。

## 4 · 拒绝后重新申请

[SaveNote](ApprovalLesson.cs) 声明 `RequiresConfirmation: true` 和高风险级别。第一次 `RunAsync` 返回 `PendingApproval` 后，程序检查是否确实停在 `AwaitingApproval`，并显示目标和内容。`approval` 命令在代码里模拟一次拒绝，检查已保存的决定、执行次数和目标文件。拒绝后写入次数必须为零。

程序随后用原线程发出一条**新的用户请求**。新审批编号必须与被拒绝的编号不同。模型脚本只采用当前用户消息之后的工具结果，避免误用上轮拒绝。批准以后核对调用编号、执行次数和文件内容。文件用 `FileMode.CreateNew` 创建，即使路径被占用也不会覆盖。示例只有固定内容和固定目录，在线模式不注册它。

## 5 · 自己决定是否恢复写入

使用同一构建配置和目录，依次运行两条独立命令。先暂停，等待进程真正退出。

```sh
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- pause
```

记下 PID、目标和审批编号。核准后在新进程批准。

```sh
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- resume approve
```

如果不想写入，将第二条命令末尾换成 `resume reject`。两种决定只能选一次。再次执行 `resume approve` 应返回失败，目标保持原状。重复练习请重新执行 `pause`。有待处理请求时重复 `pause` 会停止。

两条命令共用输出目录下的 `.quickstart/manual/restart.sqlite`，不会接管默认演示的随机目录。`QueryApprovalsAsync` 筛选本 Agent 的待处理请求。程序核对最新检查点和原线程消息，再把取回的 `SessionId`、`ThreadId`、`ApprovalId` 与用户决定一起交给 `TryResumeApprovalAsync`。不要重新提交原任务。

这个练习覆盖正常退出后继续处理待审批动作。它没有模拟执行中断电、审批权撤销、多人同时恢复或任意外部服务的恰好一次写入。目标已存在、恢复不确定时应停下核实。不要在两个恢复命令之间清理编译输出。练习结束且没有待处理请求时，可自行移除该示例输出下的 `.quickstart`。不要提交数据库、个人配置或真实对话。

## 可选 · 接入真实模型

只有 `hello --live` 和 `tool --live` 进入 [LiveModel](Program.cs)。先确认你有访问相应服务的权限和预算。它使用 `OpenAiCompatibleModelClient`，向指定的 HTTPS Chat Completions 地址发送合成问题。`hello` 会发送两轮，第二轮要求流式响应。`tool` 可产生多次模型请求，东店样例金额会随工具结果发送。供应商可能按调用和用量收费。不要把真实业务资料放入夹具。真实模型的回复和本次会话会保存在本地 SQLite 中。

在受信任的终端为当前进程设置这些变量。避免把密钥粘贴进命令历史、源码、截图和配置文件。本示例不会自动读取 `.env` 文件。

| 环境变量 | 值 |
| --- | --- |
| `AGENTKERNEL_MODEL_ENDPOINT` | 供应商完整 HTTPS 地址，例如 `https://api.openai.com/v1/chat/completions`。要求不含用户名、查询参数或片段，禁用自动重定向 |
| `AGENTKERNEL_MODEL_NAME` | 账户有权使用、支持相应流式或工具协议的模型名 |
| `AGENTKERNEL_MODEL_API_KEY` | 由本机密钥管理工具注入的 API Key，默认以 Bearer 方式提交 |

以下命令会尝试访问收费服务，请只按需选择。不要在自动化测试中运行。

```sh
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- hello --live
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-build -- tool --live
```

| 现象 | 检查方法 |
| --- | --- |
| 提示缺运行时或无法还原 | 查看 `dotnet --list-sdks`、`dotnet --list-runtimes`，确认有与输出目录目标匹配的运行时、项目引用齐全且 NuGet 源可用 |
| 找不到待审批记录 | 检查 `pause` 和 `resume` 的构建配置、输出目录和数据库是否一致。默认演示自动处理自己的审批 |
| 子进程启动失败 | 查看本机进程运行限制，逐条手工执行 `pause` 和 `resume` 即可测试同一恢复路径 |
| 真实模式未通过 | 工具不打印响应体和密钥。检查三项环境变量、端点、模型权限、服务限额以及协议支持。若模型直接猜答案、重复查询或改变单位，第二课的严格示例检查可能失败。先核对实际调用记录与费用再决定是否重试 |

成功退出码为 0，运行或校验失败为 1，参数错误为 2。可以离线运行 `--help` 查看主要命令。这里演示的是脚本模型与公开接口的组合，线上供应商效果需要独立实测。
