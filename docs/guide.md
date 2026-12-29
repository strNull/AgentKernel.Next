# 从第一次请求到重开审批

请先运行[五课示例](../examples/AgentKernel.QuickStart/README.md)。以下路径相对仓库根目录。应用自主管理身份、数据目录、访问许可和展示方式。

```mermaid
flowchart TD
    H["应用与 AgentProfile"] --> K["AgentKernel"]
    K --> R["DefaultAgentWorkflowRuntime"]
    R --> C["构建上下文"]
    C --> M["模型调用与协议适配"]
    M --> Q{"请求工具？"}
    Q -->|否| A["返回最终消息或错误"]
    Q -->|是| P{"目录与策略检查"}
    P -->|允许| T["工具执行器"]
    P -->|需批准| W["持久化审批与检查点"]
    W -->|应用提交决定| P
    P -->|拒绝| F["补齐调用结果"]
    T --> F
    F --> C
    R --> S["会话与执行存储"]
    W --> S
```

### 装配和运行

1. 先引用 Core 和所需的存储、模型项目。Abstractions 定义 IModelClient、IToolExecutor、消息与结果。QuickStart 的 OfflineModel 实现协议，用脚本确定下一次请求。接入线上服务时应自行配置数据披露范围、端点和预算。
2. [Lessons.cs](../examples/AgentKernel.QuickStart/Lessons.cs) 中使用 AgentKernelBuilder.Create、WithModelClient、WithSqliteRuntimeStore 和 BuildAsync。用 await using 确保释放。即使纯聊天，也应像 HelloAsync 一样提供空的 ToolExecutorRouter。不要把空白名单当成禁用开关，需显式禁止 AllowToolCalls 或不注册工具。
3. AgentProfile.CreateBasic 指定稳定身份。首次 RunAsync 传入 AgentHostTurnInput。追问复用会话及结果中的 Thread.ThreadId。RunStreamingAsync 用 IAgentStreamSink.PublishAsync 展示 ModelToken。最后核查 IsCompleted、PendingApproval、AssistantMessage、ToolResults，主动处理异常和取消。
4. 把输入、身份和资料限定在同一授权范围。历史消息和工具输出可能再次发往提供方。对日志先脱敏。切换租户必须分隔目录、会话、工具授权和模型配置。

### 增加只读工具

从 [SalesTools.cs](../examples/AgentKernel.QuickStart/SalesTools.cs) 复制 ReadSales 的完整结构，改成查询自己的固定资料。保持以下约束。

- 使用唯一 ToolId，在 ToolDefinition 提供用途、参数 JSON Schema、风险和副作用。示例只接受 east 或 west，执行器再次核对，使用固定映射。
- 实现 IToolExecutor.ExecuteAsync，透传 CancellationToken。成功和失败都要保留同一 CallId 和 ToolId。不要要求模型猜测执行结果。
- 同时通过 WithToolCatalog 声明描述和 AddToolExecutor 注册执行器。只注册一侧不能完成请求。用 SalesAsync 检查调用次序和各次回填。多轮示例顺序读取两份资料再求和，与同一响应里并列的多条调用不同。
- 写入工具还要在实际执行时复核权限、目标、原状态和幂等标识。对超时后未知结果先读回。不能用无条件重试代替对账。

### 审批、持久化与故障

[ApprovalLesson.cs](../examples/AgentKernel.QuickStart/ApprovalLesson.cs) 的 RequestAsync 核对 PendingApproval 和 AwaitingApproval。应用应显示目标和内容并获取明确决定。使用 AgentHostApprovalResumeInput 提交 session、thread、approval 和选择，调用 TryResumeApprovalAsync。查询 GetApprovalResolutionAsync 再核对结果。拒绝时原调用不执行，再次申请必须生成新编号。重启后 QueryApprovalsAsync、GetLatestCheckpointAsync、GetThreadMessagesAsync 验证重开的身份、状态和上下文。

SQLite 在本例负责跨进程存储。FileSystem 适合可检查的本地文件，InMemory 用于临时执行。不同后端的高级能力需逐接口确认。Job 的排队、租约、重试和执行记录由 DefaultAgentRunJobRunner 等模块协调。工具已产生外部影响时，持久化回执仍可能失败。应用须保留对账入口。

模型适配器分为 OpenAICompatible 和 OpenAIResponses。QuickStart 只演示前者的 Chat Completions。工具和流支持取决于具体端点。使用显式配置，避免向错误地址发送环境变量中的凭据。模型示例的启动参数、完整端点格式和失败处理见教程。

## 先选存储，再决定恢复承诺

下表记录三个内置组合存储在本版中直接实现的接口。宿主可以另外提供适配器。接口存在仅表示可接线，跨进程行为应另行验证。

| 接口 | SQLite | 文件 | 内存 |
|---|---|---|---|
| IAgentRuntimeStore、IApprovalStore、IToolExecutionStateStore | 有 | 有 | 有 |
| IAgentExecutionJobBoundaryStore | 有 | 有 | 有 |
| IExternalInputStore | 无 | 无 | 有 |
| IAgentExecutionExternalInputStore | 无 | 有 | 无 |
| IAgentExecutionTerminalizationStore | 无 | 有 | 无 |
| IAgentExecutionVerificationFeedbackStore、IExecutionEvaluationAdviceStore | 无 | 有 | 无 |

内存随进程消失。文件后端逐文件保护，多个文件不构成单次提交。SQLite 示例只演示特定待审批状态在同一数据库重开，不能将 SQLite 事务扩大到外部工具和网络调用。

### 容易误判的返回值

向静态目录注册 echo、将执行器注册为 echo_v2 时，模型可能看见 echo。若没有匹配的执行器或后备路由，工具结果会报告 Unsupported，模型仍可给出最终解释。读取 CapabilityPackWarnings 以发现部分组装错误，再检查 ToolResults。自定义动态目录、执行管道、全局后备执行器不能靠这一组静态检查证明安全。仅注册执行器也不会把工具自动开放给模型。

| 阶段 | 常用入口 | 交给宿主的判断 |
|---|---|---|
| 运行 | RunAsync、RunStreamingAsync | 处理取消、异常和最终结果。失败时保留可追踪的请求编号 |
| 预检 | TryRunAsync、TryResumeApprovalAsync | 检查预检结论和可空的 Result，拒绝时禁止擅自改用直接执行 |
| 查看 | GetApprovalResolutionAsync、ToolResults | 对照原调用标识、当前授权和实际效果 |
| 高级 | 长期作业、租约与决策 | 引入前按具体后端和崩溃位置单独验收 |
