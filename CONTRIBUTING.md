# 贡献与验证

功能冻结，有限维护。仅考虑影响可用性、正确性和安全边界的修复。当前源码处于授权评审期，尚未开放外部贡献。确认正式许可证和维护渠道后再提交改动。请只提交有权授权的代码，使用原创、可重新生成的输入样本。安全问题请按 [SECURITY.md](SECURITY.md) 私下处理。

## 提交前

1. 记录 SDK、目标框架、操作系统及复现命令。在独立空目录复现。最小失败样本应说明期望与实际效果。
2. 对行为改动先固化失败路径，再修复。避免依赖真实服务、桌面状态、个人配置或密钥。保留取消、拒绝、撤权及恢复失败等反例。
3. 还原解决方案，分别构建 Debug 与 Release，运行受影响测试、全量测试和离线五课。命令见 [复验说明](docs/support.md)。进程测试应使用同一配置的探针，测试计数为零时应调查发现机制。
4. 说明数据兼容性、对宿主的影响和手工验证边界。不要提交构建目录、对话、数据库、密钥、个人路径或原始诊断日志。

## 选取首轮回归

| 改动 | 起点 | 测试类名筛选 |
|---|---|---|
| 组装和工具目录 | Core/AgentKernel.cs、StaticToolCatalog.cs | AgentKernelBuilderTests |
| 流式协议 | Providers.OpenAICompatible 和 Providers.OpenAIResponses | OpenAiCompatibleProviderConformanceTests、OpenAiResponsesProviderConformanceTests |
| 多步与审批 | Core/DefaultAgentWorkflowRuntime 及相关分文件 | MultiToolExecutionTests、ApprovalContinuationDurableEndToEndTests |
| 持久化与进程竞争 | Infrastructure.Sqlite、Infrastructure.FileSystem | RuntimeRecoveryBoundaryTests、AgentDecisionStoreTests |

~~~powershell
dotnet test tests/AgentKernel.Next.Core.Tests -c Release --no-build --filter "FullyQualifiedName~AgentKernelBuilderTests"
~~~

在变更说明中列出失败、复测、未执行项，区分确定性模拟与真实服务。
