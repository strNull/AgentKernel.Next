# 安全边界与报告方式

## 报告

本仓库已启用 GitHub 私密漏洞报告。请登录 GitHub，通过 [Report a vulnerability](https://github.com/strNull/AgentKernel.Next/security/advisories/new) 私下报告影响当前源码预览版的问题。也可以从 [Security Advisories](https://github.com/strNull/AgentKernel.Next/security/advisories) 进入。若入口不可用，请仅在公开议题中请求私密联系方式，不要披露细节。

提供受影响提交、运行环境、最小合成案例、期望边界和影响。不要发送密钥、真实对话、客户文档、数据库、访问令牌或未经脱敏的请求与响应。意外暴露的凭据应由其持有人撤销并替换。

## 宿主责任

- 模型输出、历史消息、检索资料和工具输出都需要校验。按身份限制会话、存储目录、资源范围和有效授权。静态目录的空白名单表示不限。关闭工具调用应显式设置 AllowToolCalls 为 false，并使用无可执行工具的路由。
- 审批绑定具体执行意图，临执行前再次检查目标与当前权限。不要把取消当作撤销已完成的操作。收到不确定回执时，先核实目标再决定是否重试。
- 优先使用离线示例和无敏感信息的可写目录。SQLite 与文件可能保留会话和工具返回值。由宿主管理本地访问权限、备份与生命周期。PowerShell 执行器使用宿主进程权限。
- 切换端点前更换资料目录。MinimalDemo 默认使用 `.agentkernel-demo`，Console 默认使用 `.agentkernel-next` 和 `skills`。建议运行前将 `AGENTKERNEL_DEMO_DATA_DIR`、`AGENTKERNEL_STORE_DIR` 和 `AGENTKERNEL_SKILLS_DIR` 分别指向相互隔离的空目录。线上模式需 --live，Console 还需 --enable-tools 才开启本机工具。
- 明确指定信任的完整端点、模型及凭据。OpenAiCompatibleModelOptions.FromEnvironment 有默认公共端点。QuickStart 的真实模式要求显式 HTTPS 地址并禁止自动重定向。宿主自行管理传输和日志脱敏。
- 公开部署前在受支持的运行时重新构建并使用最新依赖公告审核完整依赖图。离线包验签不包含实时吊销检查。