# 第三方依赖与通知

2026-12-29 · 源码候选。仅从 [NuGet.org](https://api.nuget.org/v3/index.json) 还原。仓库不附带外部包、DLL、SDK、二进制分发或其缓存。主项目的许可不改变第三方权利。GitHub Actions 仅使用 [checkout](https://github.com/actions/checkout) 及 [setup-dotnet](https://github.com/actions/setup-dotnet) 官方动作，未复制动作源码。

**范围**　16 个项目 XML 显式引用 7 个不同包。下表另外列出在 Windows x64 旧目标对照还原中出现的 15 个传递依赖。按整个方案区分直接和传递。应用范围包括宿主和示例。表中“未见”指压缩包中未见独立命名的许可或通知文件。末列是版本页的弃用提示。[22 个包的 SHA-256](docs/packages.sha256) 供对照，无法锁定 net10.0 的实际依赖图。目标 SDK 还原受阻，清单待与 graph.json 比对。

| 包及版本 | 引用 | 范围 | 许可依据 | 包内文件 | 弃用 |
|---|---|---|---|---|---|
| [Microsoft.Data.Sqlite.Core/8.0.24](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/8.0.24) | 直接 | 应用 | MIT | 未见 | — |
| [Microsoft.Extensions.DependencyInjection.Abstractions/8.0.2](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/8.0.2) | 直接 | 应用 | MIT | LICENSE.TXT、THIRD-PARTY-NOTICES.TXT | — |
| [Microsoft.Extensions.Logging.Abstractions/8.0.2](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/8.0.2) | 直接 | 应用 | MIT | LICENSE.TXT、THIRD-PARTY-NOTICES.TXT | — |
| [SQLitePCLRaw.bundle_e_sqlite3/2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.13) | 直接 | 应用 | Apache-2.0 | 未见 | — |
| [SQLitePCLRaw.core/2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.13) | 传递 | 应用 | Apache-2.0 | 未见 | — |
| [SQLitePCLRaw.lib.e_sqlite3/2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.lib.e_sqlite3/2.1.13) | 传递 | 应用 | Apache-2.0 | 未见 | — |
| [SQLitePCLRaw.provider.e_sqlite3/2.1.13](https://packages.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/2.1.13) | 传递 | 应用 | Apache-2.0 | 未见 | — |
| [System.Memory/4.5.3](https://www.nuget.org/packages/System.Memory/4.5.3) | 传递 | 应用 | MIT 包内全文 | LICENSE.TXT、THIRD-PARTY-NOTICES.TXT | — |
| [Microsoft.CodeCoverage/17.12.0](https://www.nuget.org/packages/Microsoft.CodeCoverage/17.12.0) | 传递 | 测试 | MIT | ThirdPartyNotices.txt、同文副本 | — |
| [Microsoft.NET.Test.Sdk/17.12.0](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.12.0) | 直接 | 测试 | MIT | 未见 | — |
| [Microsoft.TestPlatform.ObjectModel/17.12.0](https://www.nuget.org/packages/Microsoft.TestPlatform.ObjectModel/17.12.0) | 传递 | 测试 | MIT | 未见 | — |
| [Microsoft.TestPlatform.TestHost/17.12.0](https://www.nuget.org/packages/Microsoft.TestPlatform.TestHost/17.12.0) | 传递 | 测试 | MIT | ThirdPartyNotices.txt | — |
| [Newtonsoft.Json/13.0.1](https://www.nuget.org/packages/Newtonsoft.Json/13.0.1) | 传递 | 测试 | MIT | LICENSE.md | — |
| [System.Reflection.Metadata/1.6.0](https://www.nuget.org/packages/system.reflection.metadata/1.6.0) | 传递 | 测试 | MIT 包内全文 | LICENSE.TXT、THIRD-PARTY-NOTICES.TXT | — |
| [xunit.abstractions/2.0.3](https://www.nuget.org/packages/xunit.abstractions/2.0.3) | 传递 | 测试 | 仅 URL，待核 | 未见 | — |
| [xunit.analyzers/1.16.0](https://www.nuget.org/packages/xunit.analyzers/1.16.0) | 传递 | 测试 | Apache-2.0 | 未见 | — |
| [xunit.assert/2.9.2](https://www.nuget.org/packages/xunit.assert/2.9.2) | 传递 | 测试 | Apache-2.0 | 未见 | 弃用 |
| [xunit.core/2.9.2](https://www.nuget.org/packages/xunit.core/2.9.2) | 传递 | 测试 | Apache-2.0 | 未见 | 弃用 |
| [xunit.extensibility.core/2.9.2](https://www.nuget.org/packages/xunit.extensibility.core/2.9.2) | 传递 | 测试 | Apache-2.0 | 未见 | 弃用 |
| [xunit.extensibility.execution/2.9.2](https://www.nuget.org/packages/xunit.extensibility.execution/2.9.2) | 传递 | 测试 | Apache-2.0 | 未见 | 弃用 |
| [xunit.runner.visualstudio/2.8.2](https://www.nuget.org/packages/xunit.runner.visualstudio/2.8.2) | 直接 | 测试 | Apache-2.0 | 未见 | — |
| [xunit/2.9.2](https://www.nuget.org/packages/xunit/2.9.2) | 直接 | 测试 | Apache-2.0 | 未见 | 弃用 |

## 核对结果与发布前动作

- 上表的包均通过本地文件哈希及离线签名检查。4 个 SQLitePCLRaw 包只见 NuGet.org 仓库主签。复验时按[说明](docs/support.md)检查所有实际包的来源、签名链与吊销查询、[NuGetAudit](https://learn.microsoft.com/en-us/nuget/concepts/auditing-packages) 和弃用报告。静态包页不能证明没有安全问题。
- System.Memory 4.5.3 与 System.Reflection.Metadata 1.6.0 均附 MIT 正文和第三方通知。xunit.abstractions 2.0.3 仅提供可变链接。旧 DLL 标注 Outercurve Foundation，[上游 2018-07-31 固定提交](https://github.com/xunit/abstractions.xunit/blob/f62f6907f7a209865fe9cbbd99612c0a28fe4bf5/license.txt) 在 2.0.3 发布前声明源码默认 Apache-2.0。包未绑定该提交，不能据此授权分发这些 DLL。适配器也包含副本。xUnit 2.9.2 系列有五个弃用提示。暂不迁移测试主版本。
- Microsoft.CodeCoverage 通知列 Mono.Cecil 0.11.3，所附 DLL 产品版本为 0.11.5.0。TestHost 及 CodeCoverage 含诊断组件。若要分发任何二进制，先逐文件核准微软再分发条件、版本、版权和 NOTICE。保持 MIT 文本、Apache-2.0 条款及实际适用通知。源包不附这些文件。
- 已移除未使用的 coverlet.collector 6.0.0。其内嵌 Newtonsoft.Json 9.0.1 位于[公告](https://github.com/advisories/GHSA-5crp-9r3c-p9vr)版本范围。上表独立的 13.0.1 达到该条修复版本。未断言旧组件曾被加载。
- SQLitePCLRaw 的 Apache-2.0 声明与 [SQLite 核心](https://sqlite.org/copyright.html) 分开核对。Windows x64 的 e_sqlite3.dll 对应 [SQLite 3.53.3](https://sqlite.org/releaselog/3_53_3.html)，SHA-256 为 `b7385d722c83fb52142a00477a726723745916d22a555711ee89834c1111fb2e`。[SQLite 公告](https://sqlite.org/cves.html)列有 3.54.0 修复项。结合实际加载版本、启用特性和输入来源逐条判定。不要用未知来源的 SQLite 文件作演示。
- 上述核对不涵盖其他 RID、自包含部署或外部宿主。计划分发时重新生成实际物料表，保留对应授权及必要署名。在完成目标框架复验之前保持评审状态。
