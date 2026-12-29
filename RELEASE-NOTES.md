# AgentKernel.Next v0.1.0-rc.1

这是首个公开源码预览版。作者为[大司农](https://github.com/strNull)，项目采用 [MIT 许可证](LICENSE)。功能冻结，有限维护。本版只提供源码、测试、教学示例与文档，不发布 NuGet 包或二进制安装程序。

## 可以尝试什么

- 在同一线程流式追问，让模型依次读取两份日报并调用求和工具。逐项核对工具返回值和 3985 分的结果。
- 拒绝一次写入，检查便签未被修改。重新发起请求，在另一个进程打开 SQLite 存储，恢复待审批调用，核对权限后批准。
- 在[独立应用](eng/consumer/Program.cs)中引用源码，使用本地模型实现获得 Pong。详见[最小接入与架构说明](README.md)。

## 运行五课

在 Windows x64 上安装稳定版 .NET 10 SDK，使用可写的完整源码目录，首次还原需访问 NuGet.org。在仓库根目录执行下列命令。默认五课无需模型账号和密钥。

~~~powershell
dotnet restore examples/AgentKernel.QuickStart -m:1 --configfile NuGet.Config
dotnet run --project examples/AgentKernel.QuickStart -c Release --no-restore -p:BuildInParallel=false
~~~

[五课教程](examples/AgentKernel.QuickStart/README.md)包含手动审批步骤。完整验收还需 Git、PowerShell 7.2+ 及配套的 ASP.NET Core 运行时，执行 `pwsh -NoProfile -File ./eng/Verify-Release.ps1`。

## 验收与限制

Windows x64 使用 .NET SDK 10.0.405 和运行时 10.0.16。16 个项目构建通过，Release 全量 2863 项和 Debug 核心 384 项全部通过，均无跳过。两轮五课和独立应用验证通过。按提交核对 [Windows CI](https://github.com/strNull/AgentKernel.Next/actions/workflows/ci.yml)。

真实模型端点及其他平台未经验证。长期托管和复杂恢复仍属实验能力。外部写入无全局恰好一次保证，宿主负责隔离、授权与结果核对。复用存储前请先备份。详见[支持范围](docs/support.md)、[依赖声明](THIRD-PARTY.md)和[安全指南](SECURITY.md)。
