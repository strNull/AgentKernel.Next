# 支持边界与复验

2026-12-29 · Windows x64，全部 16 项目只面向 net10.0。[.NET 10 LTS 支持周期](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)与项目验收分开判断。当前为功能冻结的源码预览版，尚无稳定发行版。下表按证据范围说明边界。

| 等级 | 场景与证据 | 边界 |
|---|---|---|
| Windows x64 离线验证 | 示例中的普通对话、同线程追问、流式预览、工具注册、多步读取和计算、拒绝后重新申请、SQLite 审批跨进程重开 | 给定有效输入与确定性模型，单机、单宿主、可核对写入。检查结果状态和实际文件 |
| 历史测试覆盖 | 固定协议报文的流截断、工具调用回填与拒绝、上下文和审批策略回归 | 只覆盖对应测试中的报文，不保证任何供应商的全部变体 |
| Limited | 真实模型、外部嵌入、费用核算、文件存储、平台工具、并发恢复 | 线上调用未执行。文件存储无跨文件事务保证。外部操作需要目标级防重、读回与审计 |
| Experimental | 长期托管、租约续作、跨任务恢复、复杂决策、记忆与检索策略、扩展宿主 | 限在可恢复的隔离环境评估。不能据此推断无人监管时长、检索质量或恢复成功率 |
| Unsupported | 任意外部副作用恰好一次、任意中断点透明恢复、未经验证的跨平台全量兼容、内置操作系统安全沙箱 | 应用需另行提供权限、隔离、确认与外部对账 |

## Windows 复验顺序

从完整源码根目录执行 [README](../README.md) 中的两条入门命令。默认五课在可写的编译输出目录中运行。使用独立、无业务数据的环境。手工运行全量测试可执行以下命令。

~~~powershell
dotnet restore AgentKernel.Next.sln -m:1 --configfile NuGet.Config --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low
dotnet build AgentKernel.Next.sln -c Release --no-restore -m:1
dotnet test tests/AgentKernel.Next.Core.Tests -c Release --no-build --logger trx
~~~

### 完整自动验收

在新的 PowerShell 7.2+ 进程中使用 [Verify-Release.ps1](../eng/Verify-Release.ps1)。需要 Windows x64、Git、访问 NuGet.org 和证书验证服务。使用已安装的稳定 10.0 SDK 时省略下载开关。脚本不改变全局 SDK 和代理设置。

~~~powershell
pwsh -NoProfile -File ./eng/Verify-Release.ps1 -DownloadSdk
~~~

1. 下载选项使用[微软 10.0.405 x64 压缩包](https://dotnet.microsoft.com/en-us/download/dotnet/thank-you/sdk-10.0.405-windows-x64-binaries-zip)并验证 SHA-512。构建输入复制到唯一临时目录。初次入门与完整方案分别使用空包目录和 CLI 目录。外部 Consumer 与完整方案共享第二轮包缓存。
2. 核对 16 个项目、声明的源、缓存、包元数据、签名、漏洞和弃用报告。检查 graph.json、vulnerable.log、deprecated.log、verify-signatures.log 及相应 stderr。人工核对原生库、内嵌组件、许可证和每条告警。
3. Release 全量及 Debug [核心集合](../eng/core-tests.txt) 以历史基数加宿主检查分别设最低 2863 和 384 项。同时检查运行完成状态、执行数、唯一执行编号和每个核心类。缺少宿主输出、失败、跳过或低于下限均需调查。检查两个 TRX、runtimeconfig 和实际加载版本。VSTest、TestHost、测试程序集及执行时 CLR 各有自己的版本。
4. 检查五课的三个 PID、审批、工具回填和外部项目的 Pong。检查控制台给出的 evidence 路径。summary.json 记录命令参数、时长和失败位置。TECHNICAL_CHECKS_PASSED 只表示脚本检查结束。原始日志、TRX、包和临时目录留在本机，包含路径和合成数据，不要公开上传。[Windows CI](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml) 对 main 推送及手动运行执行同一脚本。控制台摘要包含 SDK 版本、检查状态、测试计数、弃用包、警告和步骤耗时。请按提交核对结果。

NU1301 时先确认官方源与组织批准的网络配置。缺少 10.0 SDK 时检查 `dotnet --list-sdks`。仅有运行时无法完成构建。单个进程测试需先构建同配置的 ProcessProbe。保留首次失败，排查负载和权限后再复测。

## 故障处置

- 仅有增量而没有终止信号时，保留预览提示并提示失败。工具调用需完整的结束原因、调用信息和有效参数才能进入执行流程。显式 length 或 content_filter 可能只在适配器层提供诊断。
- 遇到权限变化或审批失效，先拒绝原请求并复核工具目录，再明确发起新请求。不要缓存过去的允许结果。
- 对已开始但缺回执的执行，核对外部目标、流水和本地记录。无法确定状态时保留现场。取消不保证已执行的外部动作被撤销。
- 文件损坏时先复制现场再恢复可信备份。单个文件的原子替换不涵盖其他文件、外部服务或断电保证。

## 本地复验记录

Windows x64，SDK 10.0.405，运行时 10.0.16。空缓存首轮还原、构建与五课合计 17.613 秒，不计 SDK 安装。第二个空缓存还原了 16 个项目、20 个不同的包，Release 构建无警告或错误。实际签名、弃用及原生库范围见[依赖清单](../THIRD-PARTY.md)。

Release 全量 2863 项和 Debug 核心 384 项均通过，零失败、零跳过。两次五课均通过，独立工程返回 Pong。

验收通过需同时满足脚本成功退出和汇总状态为 TECHNICAL_CHECKS_PASSED。请分别核对 Release 全量、Debug 核心、两次五课和独立工程的结果。测试使用合成输入，未验证线上服务。
