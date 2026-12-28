using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;

namespace AgentKernel.Next.Core.Tests;

public sealed class AgentKernelBuilderTests
{
    [Fact]
    public async Task BuildAsync_ComposesKernelFromCapabilityPacks()
    {
        CapabilityPackDefinition pack = CreatePack("builder.pack");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(pack)
            .BuildAsync();

        Assert.Single(kernel.CapabilityPacks);
        Assert.NotNull(kernel.ToolExecutionStateStore);
        Assert.True(kernel.CapabilityRegistry.TryGetDefinition("builder.pack.capability", out _));
        Assert.True(kernel.ToolCatalog.TryGetDefinition("builder.pack.tool", out _));

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-builder", "Builder", "Test agent."),
            new AgentRunRequest(
                "session-builder",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        Assert.True(result.IsCompleted);
        Assert.Equal("ready", result.AssistantMessage?.GetPrimaryText());
    }

    [Fact]
    public async Task BuildAsync_UsesAdditionalToolExecutionMiddleware()
    {
        CountingMiddleware middleware = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "checking"),
                    new[]
                    {
                        new ToolCall("call-builder", "builder.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("builder"))
            .AddToolExecutionMiddleware(middleware)
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-middleware", "Middleware", "builder"),
            new AgentRunRequest(
                "session-middleware",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool")));

        Assert.True(result.IsCompleted);
        Assert.Equal(1, middleware.InvokeCount);
        Assert.Single(result.ToolResults);
    }

    [Fact]
    public async Task BuildAsync_UsesCustomToolArgumentValidator()
    {
        RejectingToolArgumentValidator validator = new();
        CapturingToolExecutor executor = new("should-not-run");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "checking"),
                    new[]
                    {
                        new ToolCall("call-custom-validator", "builder.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(executor)
            .WithToolArgumentValidator(validator)
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("builder"))
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-validator", "Validator", "builder"),
            new AgentRunRequest(
                "session-validator",
                MultimodalMessageFactory.Text(MessageRole.User, "run tool")));

        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.True(result.IsCompleted);
        Assert.Equal(1, validator.CallCount);
        Assert.Equal(0, executor.CallCount);
        Assert.False(toolResult.Success);
        Assert.Equal(ToolExecutionFailureKind.InvalidArguments, toolResult.FailureKind);
        Assert.Equal("tool.validation.custom", toolResult.Code);
        Assert.Equal("custom validator rejected arguments", toolResult.Metadata?[ToolExecutionMetadataKeys.ValidationError]);
    }

    [Fact]
    public async Task ExplainToolRiskAsync_ReturnsDefaultRiskSummaryWithPolicyContext()
    {
        CapabilityPackDefinition pack = CreateRiskPack();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(pack, new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-risk",
            "Risk Agent",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant(
                    "risk.capability",
                    CapabilityPermission.Modify,
                    RequiresApproval: true,
                    Scopes: new[]
                    {
                        new CapabilityScope("path", "C:\\temp", CapabilityScopeMatchKind.Prefix)
                    })
            });

        ToolRiskSummary? summary = await kernel.ExplainToolRiskAsync(new ToolRiskExplainRequest(
            "risk.tool",
            agent,
            new ToolCall("call-risk", "risk.tool", "{}")));

        Assert.NotNull(summary);
        Assert.Equal("risk.tool", summary.ToolId);
        Assert.True(summary.IsAllowed);
        Assert.True(summary.RequiresApproval);
        Assert.Equal(ToolRiskLevel.Critical, summary.EffectiveRiskLevel);
        Assert.Equal(CapabilityPermission.Modify, summary.RequiredPermission);
        Assert.Equal("risk.capability", summary.CapabilityId);
        Assert.Single(summary.RequiredScopes);
        Assert.Equal(ToolPolicyDecisionCodes.ApprovalRequired, summary.PolicyCode);
        Assert.Contains(summary.Factors, factor => factor.Code == ToolRiskFactorCodes.PolicyApprovalRequired);
        Assert.Contains(summary.Factors, factor => factor.Code == ToolRiskFactorCodes.Destructive);
        Assert.Contains(summary.Factors, factor => factor.Code == ToolRiskFactorCodes.NotCancellable);
        Assert.Contains(summary.Factors, factor => factor.Code == ToolRiskFactorCodes.RequiresScope);
    }

    [Fact]
    public async Task ExplainToolRiskAsync_UsesCustomToolRiskExplainer()
    {
        CountingToolRiskExplainer explainer = new();
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolRiskExplainer(explainer)
            .AddCapabilityPack(CreatePack("risk-custom"), new FakeToolExecutor())
            .BuildAsync();

        ToolRiskSummary? summary = await kernel.ExplainToolRiskAsync(
            new ToolRiskExplainRequest("risk-custom.tool"));

        Assert.NotNull(summary);
        Assert.Equal(1, explainer.CallCount);
        Assert.Equal("risk-custom.tool", explainer.LastToolId);
    }

    [Fact]
    public async Task ToolCatalogQueries_UseConfiguredToolCatalog()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePack("catalog-alpha"), new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("catalog-beta"), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-catalog",
            "Catalog",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("catalog-beta.capability", CapabilityPermission.Execute)
            },
            allowedToolIds: new[] { "catalog-beta.tool" });

        ToolDefinition? definition = await kernel.GetToolDefinitionAsync("CATALOG-ALPHA.TOOL");
        IReadOnlyList<ToolDefinition> availableTools = await kernel.GetAvailableToolsAsync(agent);

        Assert.NotNull(definition);
        Assert.Equal("catalog-alpha.tool", definition.ToolId);
        ToolDefinition availableTool = Assert.Single(availableTools);
        Assert.Equal("catalog-beta.tool", availableTool.ToolId);
    }

    [Fact]
    public async Task CapabilityCatalogQueries_UseConfiguredCapabilityRegistry()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePack("capability-alpha"), new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("capability-beta"), new FakeToolExecutor())
            .BuildAsync();

        CapabilityDefinition? definition = await kernel.GetCapabilityDefinitionAsync(
            "CAPABILITY-ALPHA.CAPABILITY");
        IReadOnlyList<CapabilityDefinition> capabilities = await kernel.GetCapabilitiesAsync();

        Assert.NotNull(definition);
        Assert.Equal("capability-alpha.capability", definition.CapabilityId);
        Assert.Contains(capabilities, capability => capability.CapabilityId == "capability-alpha.capability");
        Assert.Contains(capabilities, capability => capability.CapabilityId == "capability-beta.capability");
    }

    [Fact]
    public async Task CapabilityPackQueries_ReturnLoadedPacksAndHealth()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("pack-query-enabled"))
            .AddCapabilityPack(CreatePack("pack-query-disabled", isEnabled: false))
            .BuildAsync();

        IReadOnlyList<CapabilityPackDefinition> packs = await kernel.GetCapabilityPacksAsync();
        CapabilityPackDefinition? enabled = await kernel.GetCapabilityPackAsync("PACK-QUERY-ENABLED");
        CapabilityPackDefinition? disabled = await kernel.GetCapabilityPackAsync("pack-query-disabled");
        CapabilityPackHealth? enabledHealth = await kernel.GetCapabilityPackHealthAsync("pack-query-enabled");
        CapabilityPackHealth? disabledHealth = await kernel.GetCapabilityPackHealthAsync("PACK-QUERY-DISABLED");
        IReadOnlyList<CapabilityPackReport> reports = await kernel.GetCapabilityPackReportsAsync();
        CapabilityPackReport? enabledReport = await kernel.GetCapabilityPackReportAsync("PACK-QUERY-ENABLED");
        CapabilityPackReport? disabledReport = await kernel.GetCapabilityPackReportAsync("pack-query-disabled");

        CapabilityPackDefinition pack = Assert.Single(packs);
        Assert.Equal("pack-query-enabled", pack.PackId);
        Assert.Equal("pack-query-enabled", enabled?.PackId);
        Assert.Null(disabled);
        Assert.Equal(CapabilityPackHealthStatus.Healthy, enabledHealth?.Status);
        Assert.Equal(CapabilityPackHealthStatus.Disabled, disabledHealth?.Status);
        Assert.Equal(2, reports.Count);
        Assert.NotNull(enabledReport);
        Assert.True(enabledReport.IsLoaded);
        Assert.NotNull(enabledReport.Definition);
        Assert.Single(enabledReport.Capabilities);
        Assert.Single(enabledReport.Tools);
        Assert.NotNull(disabledReport);
        Assert.False(disabledReport.IsLoaded);
        Assert.Null(disabledReport.Definition);
        Assert.Equal(CapabilityPackHealthStatus.Disabled, disabledReport.Health.Status);
    }

    [Fact]
    public async Task GetCapabilityAccessReportAsync_ReturnsGrantStateAndEffectivePermission()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreateCapabilityAccessPack(), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-capability-access",
            "Capability Access",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant(
                    "capability-access.alpha",
                    CapabilityPermission.Read,
                    Scopes: new[]
                    {
                        new CapabilityScope("path", "C:\\temp", CapabilityScopeMatchKind.Prefix)
                    }),
                new AgentCapabilityGrant(
                    "capability-access.alpha",
                    CapabilityPermission.Modify,
                    RequiresApproval: true)
            });

        AgentCapabilityAccessReport report = await kernel.GetCapabilityAccessReportAsync(
            new AgentCapabilityAccessReportRequest(agent));
        AgentCapabilityAccessReport grantedOnly = await kernel.GetCapabilityAccessReportAsync(
            new AgentCapabilityAccessReportRequest(agent, IncludeUngranted: false));

        Assert.Equal(2, report.Capabilities.Count);
        AgentCapabilityAccessReportItem alpha = Assert.Single(
            report.Capabilities,
            item => item.Capability.CapabilityId == "capability-access.alpha");
        AgentCapabilityAccessReportItem beta = Assert.Single(
            report.Capabilities,
            item => item.Capability.CapabilityId == "capability-access.beta");
        Assert.True(alpha.IsGranted);
        Assert.Equal(CapabilityPermission.Modify, alpha.EffectivePermission);
        Assert.True(alpha.RequiresApproval);
        Assert.Single(alpha.EffectiveScopes);
        Assert.False(beta.IsGranted);
        Assert.Equal(CapabilityPermission.None, beta.EffectivePermission);
        Assert.Single(grantedOnly.Capabilities);
        Assert.Equal("capability-access.alpha", grantedOnly.Capabilities[0].Capability.CapabilityId);
    }

    [Fact]
    public async Task SkillCatalogQueries_UseConfiguredSkillRegistry()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithSkillRegistry(new StaticSkillRegistry(new[]
            {
                new SkillDefinition("skill-alpha", "Alpha", "Alpha skill.", "alpha prompt"),
                new SkillDefinition("skill-beta", "Beta", "Beta skill.", "beta prompt")
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-skill-catalog",
            "Skill Catalog",
            "Test agent.",
            enabledSkillIds: new[] { "skill-beta" });

        SkillDefinition? definition = await kernel.GetSkillDefinitionAsync("SKILL-ALPHA");
        IReadOnlyList<SkillDefinition> availableSkills = await kernel.GetAvailableSkillsAsync(agent);
        AgentSkillAccessReport report = await kernel.GetSkillAccessReportAsync(
            new AgentSkillAccessReportRequest(agent));
        AgentSkillAccessReport enabledOnly = await kernel.GetSkillAccessReportAsync(
            new AgentSkillAccessReportRequest(agent, IncludeDisabled: false));

        Assert.NotNull(definition);
        Assert.Equal("skill-alpha", definition.SkillId);
        SkillDefinition availableSkill = Assert.Single(availableSkills);
        Assert.Equal("skill-beta", availableSkill.SkillId);
        Assert.Equal(2, report.Skills.Count);
        AgentSkillAccessReportItem alpha = Assert.Single(
            report.Skills,
            item => item.Skill.SkillId == "skill-alpha");
        AgentSkillAccessReportItem beta = Assert.Single(
            report.Skills,
            item => item.Skill.SkillId == "skill-beta");
        Assert.False(alpha.IsEnabled);
        Assert.False(alpha.MatchedExplicitAllowlist);
        Assert.True(beta.IsEnabled);
        Assert.True(beta.MatchedExplicitAllowlist);
        Assert.Single(enabledOnly.Skills);
        Assert.Equal("skill-beta", enabledOnly.Skills[0].Skill.SkillId);
    }

    [Fact]
    public async Task PreflightToolUseAsync_ReturnsPolicyValidationAndRisk()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePreflightPack(), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-preflight",
            "Preflight",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("preflight.capability", CapabilityPermission.Read)
            });

        ToolUsePreflightResult valid = await kernel.PreflightToolUseAsync(
            new ToolUsePreflightRequest(
                agent,
                new ToolCall("call-preflight-valid", "preflight.tool", "{\"path\":\"C:/temp/a.txt\"}")));
        ToolUsePreflightResult invalid = await kernel.PreflightToolUseAsync(
            new ToolUsePreflightRequest(
                agent,
                new ToolCall("call-preflight-invalid", "preflight.tool", "{}")));
        ToolUsePreflightResult missing = await kernel.PreflightToolUseAsync(
            new ToolUsePreflightRequest(
                agent,
                new ToolCall("call-preflight-missing", "missing.tool", "{}")));

        Assert.True(valid.CanExecute);
        Assert.True(valid.PolicyDecision.IsAllowed);
        Assert.True(valid.ArgumentValidation.IsValid);
        Assert.NotNull(valid.RiskSummary);
        Assert.Equal("preflight.tool", valid.ToolDefinition?.ToolId);

        Assert.False(invalid.CanExecute);
        Assert.Equal(ToolExecutionResultCodes.InvalidArguments, invalid.ArgumentValidation.Code);
        Assert.Contains("path", invalid.ArgumentValidation.Error, StringComparison.OrdinalIgnoreCase);

        Assert.False(missing.CanExecute);
        Assert.Null(missing.ToolDefinition);
        Assert.Equal(ToolPolicyDecisionCodes.ToolNotFound, missing.PolicyDecision.Code);
        Assert.Equal(ToolExecutionResultCodes.NotFound, missing.ArgumentValidation.Code);
        Assert.Null(missing.RiskSummary);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_ReturnsModelCapabilityIssues()
    {
        CapabilityPackDefinition pack = CreatePack("model-preflight");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new LimitedModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .AddCapabilityPack(pack)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-model-preflight",
            "Model Preflight",
            "Test agent.");
        ModelCompletionRequest modelRequest = CreateModelPreflightRequest(agent, pack.Tools[0]);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(modelRequest, RequireStreaming: true));

        Assert.False(result.IsCompatible);
        Assert.Equal("limited-provider", result.Capabilities.ProviderName);
        Assert.True(result.HasVisionInput);
        Assert.True(result.RequiresStructuredOutput);
        Assert.True(result.RequiresToolCalling);
        Assert.True(result.RequiresStreaming);
        Assert.Contains(result.Issues, issue => issue.Code == ModelRequestCompatibilityIssueCodes.VisionUnsupported);
        Assert.Contains(result.Issues, issue => issue.Code == ModelRequestCompatibilityIssueCodes.StructuredOutputUnsupported);
        Assert.Contains(result.Issues, issue => issue.Code == ModelRequestCompatibilityIssueCodes.ToolCallingUnsupported);
        Assert.Contains(result.Issues, issue => issue.Code == ModelRequestCompatibilityIssueCodes.StreamingUnsupported);
    }

    [Fact]
    public async Task PreflightRunAsync_ReturnsProfileToolSkillAndModelReadiness()
    {
        CapabilityPackDefinition pack = CreatePack("run-preflight");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new LimitedModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .WithSkillRegistry(new StaticSkillRegistry(new[]
            {
                new SkillDefinition("run-preflight.skill", "Run Preflight Skill", "Test skill.", "prompt")
            }))
            .AddCapabilityPack(pack)
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-run-preflight",
            "Run Preflight",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("run-preflight.capability", CapabilityPermission.Execute)
            },
            enabledSkillIds: new[] { "run-preflight.skill" });

        AgentRunPreflightResult result = await kernel.PreflightRunAsync(
            new AgentRunPreflightRequest(
                agent,
                new AgentRunRequest(
                    "session-run-preflight",
                    MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                    "thread-run-preflight")));

        Assert.True(result.CanRun);
        Assert.True(result.ProfileValidation.IsValid);
        Assert.Single(result.ToolAccess.Tools);
        Assert.True(result.ToolAccess.Tools[0].IsAllowed);
        Assert.Single(result.AvailableSkills);
        Assert.Empty(result.ModelVisibleTools);
        Assert.True(result.ModelPreflight.IsCompatible);
        Assert.False(result.ModelPreflight.RequiresToolCalling);
    }

    [Fact]
    public async Task PreflightRunAsync_NormalizesHostInputBeforeCheckingModelReadiness()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new LimitedModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic(
            "agent-host-run-preflight",
            "Host Run Preflight",
            "Test agent.");

        AgentRunPreflightResult result = await kernel.PreflightRunAsync(
            new AgentHostRunPreflightRequest(
                agent,
                new AgentHostTurnInput(
                    "session-host-run-preflight",
                    "what is in this image?",
                    "thread-host-run-preflight",
                    Attachments: new[]
                    {
                        new AgentHostAttachment(
                            AgentHostAttachmentKind.Image,
                            Name: "screen.png",
                            MimeType: "image/png",
                            Data: new byte[] { 1, 2, 3 })
                    })));

        Assert.False(result.CanRun);
        Assert.True(result.ProfileValidation.IsValid);
        Assert.True(result.ModelPreflight.HasVisionInput);
        Assert.Contains(result.ModelPreflight.Issues, issue =>
            issue.Code == ModelRequestCompatibilityIssueCodes.VisionUnsupported);
        Assert.Contains(result.Request.UserMessage.Parts, part => part is ImageMessagePart);
    }

    [Fact]
    public async Task TryRunAsync_StartsOnlyWhenPreflightPasses()
    {
        AgentKernel runnableKernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "try run ok"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        AgentProfile runnableAgent = AgentProfile.CreateBasic("agent-try-run", "Try Run", "Test agent.");

        AgentRunStartResult started = await runnableKernel.TryRunAsync(
            runnableAgent,
            new AgentRunRequest(
                "session-try-run",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                "thread-try-run"));

        CountingLimitedModelClient limitedModel = new();
        AgentKernel blockedKernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(limitedModel)
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        AgentProfile blockedAgent = AgentProfile.CreateBasic("agent-try-run-blocked", "Try Run Blocked", "Test agent.");

        AgentRunStartResult blocked = await blockedKernel.TryRunAsync(
            blockedAgent,
            new AgentHostTurnInput(
                "session-try-run-blocked",
                "what is in this image?",
                "thread-try-run-blocked",
                Attachments: new[]
                {
                    new AgentHostAttachment(
                        AgentHostAttachmentKind.Image,
                        Name: "screen.png",
                        MimeType: "image/png",
                        Data: new byte[] { 1, 2, 3 })
                }));
        ConversationThread? blockedThread = await blockedKernel.GetThreadAsync("thread-try-run-blocked");

        Assert.True(started.IsStarted);
        Assert.True(started.Preflight.CanRun);
        Assert.True(started.Result?.IsCompleted);
        Assert.Equal("try run ok", started.Result?.AssistantMessage?.GetPrimaryText());
        Assert.False(blocked.IsStarted);
        Assert.False(blocked.Preflight.CanRun);
        Assert.Null(blocked.Result);
        Assert.Equal(0, limitedModel.CallCount);
        Assert.Null(blockedThread);
        Assert.Contains(blocked.Preflight.ModelPreflight.Issues, issue =>
            issue.Code == ModelRequestCompatibilityIssueCodes.VisionUnsupported);
    }

    [Fact]
    public async Task GetToolAccessReportAsync_ReturnsPolicyAndRiskPerVisibleTool()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreateToolAccessPack(), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-tool-access",
            "Tool Access",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("access.capability", CapabilityPermission.Read)
            });

        AgentToolAccessReport report = await kernel.GetToolAccessReportAsync(
            new AgentToolAccessReportRequest(agent));
        AgentToolAccessReport allowedOnly = await kernel.GetToolAccessReportAsync(
            new AgentToolAccessReportRequest(agent, IncludeDenied: false));

        Assert.Equal(2, report.Tools.Count);
        AgentToolAccessReportItem readItem = Assert.Single(
            report.Tools,
            item => item.ToolDefinition.ToolId == "access.read");
        AgentToolAccessReportItem modifyItem = Assert.Single(
            report.Tools,
            item => item.ToolDefinition.ToolId == "access.modify");
        Assert.True(readItem.IsAllowed);
        Assert.False(readItem.RequiresApproval);
        Assert.NotNull(readItem.RiskSummary);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.Allowed,
            readItem.PolicyDecision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal(
            "access.capability:Read",
            readItem.PolicyDecision.Metadata?[PolicyDecisionMetadataKeys.RequiredGrant]);
        Assert.False(modifyItem.IsAllowed);
        Assert.Equal(ToolPolicyDecisionCodes.CapabilityGrantMissing, modifyItem.PolicyDecision.Code);
        Assert.Equal(
            CapabilityPolicyDecisionCodes.DeniedMissingGrant,
            modifyItem.PolicyDecision.Metadata?[PolicyDecisionMetadataKeys.CapabilityDecision]);
        Assert.Equal(
            "access.capability:Modify",
            modifyItem.PolicyDecision.Metadata?[PolicyDecisionMetadataKeys.RequiredGrant]);
        Assert.NotNull(modifyItem.RiskSummary);
        Assert.Single(allowedOnly.Tools);
        Assert.Equal("access.read", allowedOnly.Tools[0].ToolDefinition.ToolId);
    }

    [Fact]
    public async Task GetAgentConfigurationReportAsync_AggregatesValidationCapabilitiesToolsAndSkills()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithSkillRegistry(new StaticSkillRegistry(new[]
            {
                new SkillDefinition("config.skill", "Config Skill", "Test skill.", "config prompt")
            }))
            .AddCapabilityPack(CreateToolAccessPack(), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            "agent-config-report",
            "Config Report",
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant("access.capability", CapabilityPermission.Read)
            },
            enabledSkillIds: new[] { "config.skill" });

        AgentConfigurationReport report = await kernel.GetAgentConfigurationReportAsync(
            new AgentConfigurationReportRequest(agent));

        Assert.True(report.IsValid);
        Assert.Empty(report.Validation.Issues);
        Assert.Single(report.CapabilityAccess.Capabilities);
        Assert.Equal("access.capability", report.CapabilityAccess.Capabilities[0].Capability.CapabilityId);
        Assert.Equal(2, report.ToolAccess.Tools.Count);
        Assert.Contains(report.ToolAccess.Tools, item => item.ToolDefinition.ToolId == "access.read" && item.IsAllowed);
        Assert.Contains(report.ToolAccess.Tools, item => item.ToolDefinition.ToolId == "access.modify" && !item.IsAllowed);
        SkillDefinition skill = Assert.Single(report.AvailableSkills);
        Assert.Equal("config.skill", skill.SkillId);
        Assert.NotNull(report.SkillAccess);
        AgentSkillAccessReportItem skillItem = Assert.Single(report.SkillAccess!.Skills);
        Assert.True(skillItem.IsEnabled);
        Assert.True(skillItem.MatchedExplicitAllowlist);
    }

    [Fact]
    public async Task ValidateAgentProfileAsync_ReturnsCatalogAndPolicyIssues()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithSkillRegistry(new StaticSkillRegistry(new[]
            {
                new SkillDefinition("profile.skill", "Profile Skill", "Test skill.", "profile prompt")
            }))
            .AddCapabilityPack(CreateProfileValidationPack(), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateWithCapabilities(
            string.Empty,
            string.Empty,
            string.Empty,
            new[]
            {
                new AgentCapabilityGrant(
                    "profile.capability",
                    CapabilityPermission.Read,
                    Scopes: new[]
                    {
                        new CapabilityScope(string.Empty, string.Empty)
                    }),
                new AgentCapabilityGrant("profile.capability", CapabilityPermission.None),
                new AgentCapabilityGrant("missing.capability", CapabilityPermission.Read)
            },
            new AgentExecutionPolicy(MaxToolIterations: 0, ConversationWindowSize: 0),
            allowedToolIds: new[]
            {
                "profile.modify",
                "missing.tool",
                "profile.modify"
            },
            enabledSkillIds: new[]
            {
                "profile.skill",
                "missing.skill",
                "profile.skill"
            });

        AgentProfileValidationResult result = await kernel.ValidateAgentProfileAsync(
            new AgentProfileValidationRequest(agent));

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.AgentIdRequired);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.DisplayNameRequired);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.SystemPromptEmpty);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.MaxToolIterationsInvalid);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.ConversationWindowSizeInvalid);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.ToolNotFound);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.DuplicateToolId);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.SkillNotFound);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.DuplicateSkillId);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.ExplicitToolDeniedByPolicy);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.CapabilityNotFound);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.DuplicateCapabilityGrant);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.ScopeTypeRequired);
        Assert.Contains(result.Issues, issue => issue.Code == AgentProfileValidationIssueCodes.ScopeValueRequired);
    }

    [Fact]
    public async Task BuildAsync_RoutesToolCallsToRegisteredExecutors()
    {
        CapturingToolExecutor alphaExecutor = new("alpha-ok");
        CapturingToolExecutor betaExecutor = new("beta-ok");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "using alpha"),
                    new[]
                    {
                        new ToolCall("call-alpha", "alpha.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("alpha"))
            .AddCapabilityPack(CreatePack("beta"))
            .AddToolExecutor("alpha.tool", alphaExecutor)
            .AddToolExecutor("beta.tool", betaExecutor)
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-router", "Router", "alpha"),
            new AgentRunRequest(
                "session-router",
                MultimodalMessageFactory.Text(MessageRole.User, "run alpha")));

        Assert.True(result.IsCompleted);
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.Equal("alpha.tool", toolResult.ToolId);
        Assert.Equal("alpha-ok", toolResult.Output);
        Assert.Equal(1, alphaExecutor.CallCount);
        Assert.Equal(0, betaExecutor.CallCount);
    }

    [Fact]
    public async Task BuildAsync_AddCapabilityPackWithExecutorRoutesPackTools()
    {
        CapturingToolExecutor packExecutor = new("pack-ok");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "using pack"),
                    new[]
                    {
                        new ToolCall("call-pack", "pack.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("pack"), packExecutor)
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-pack-executor", "Pack Executor", "pack"),
            new AgentRunRequest(
                "session-pack-executor",
                MultimodalMessageFactory.Text(MessageRole.User, "run pack tool")));

        Assert.True(result.IsCompleted);
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.Equal("pack.tool", toolResult.ToolId);
        Assert.Equal("pack-ok", toolResult.Output);
        Assert.Equal(1, packExecutor.CallCount);
    }

    [Fact]
    public async Task BuildAsync_WarnsWhenLoadedToolHasNoExecutorRoute()
    {
        CapturingToolExecutor alphaExecutor = new("alpha-ok");

        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("alpha"), alphaExecutor)
            .AddCapabilityPack(CreatePack("beta"))
            .BuildAsync();

        Assert.Contains(
            kernel.CapabilityPackWarnings,
            warning => warning.Contains("beta.tool", StringComparison.OrdinalIgnoreCase) &&
                       warning.Contains("no tool executor route", StringComparison.OrdinalIgnoreCase));
        CapabilityPackDiagnostic diagnostic = Assert.Single(kernel.CapabilityPackDiagnostics);
        Assert.Equal("tool.executor.missing", diagnostic.Code);
        Assert.Equal("beta", diagnostic.PackId);
        Assert.Equal("beta.tool", diagnostic.ToolId);
        Assert.Equal(CapabilityPackDiagnosticSeverity.Warning, diagnostic.Severity);
        CapabilityPackHealth alphaHealth = Assert.Single(
            kernel.CapabilityPackHealth,
            health => health.PackId == "alpha");
        CapabilityPackHealth betaHealth = Assert.Single(
            kernel.CapabilityPackHealth,
            health => health.PackId == "beta");
        Assert.Equal(CapabilityPackHealthStatus.Healthy, alphaHealth.Status);
        Assert.Equal(CapabilityPackHealthStatus.Warning, betaHealth.Status);
        Assert.Single(betaHealth.Diagnostics);
        Assert.DoesNotContain(
            kernel.CapabilityPackWarnings,
            warning => warning.Contains("alpha.tool", StringComparison.OrdinalIgnoreCase) &&
                       warning.Contains("no tool executor route", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BuildAsync_ReportsDisabledCapabilityPackHealth()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("enabled"))
            .AddCapabilityPack(CreatePack("disabled", isEnabled: false))
            .BuildAsync();

        Assert.Single(kernel.CapabilityPacks);
        Assert.Equal("enabled", kernel.CapabilityPacks[0].PackId);
        CapabilityPackHealth enabledHealth = Assert.Single(
            kernel.CapabilityPackHealth,
            health => health.PackId == "enabled");
        CapabilityPackHealth disabledHealth = Assert.Single(
            kernel.CapabilityPackHealth,
            health => health.PackId == "disabled");

        Assert.Equal(CapabilityPackHealthStatus.Healthy, enabledHealth.Status);
        Assert.Equal(CapabilityPackHealthStatus.Disabled, disabledHealth.Status);
        CapabilityPackDiagnostic diagnostic = Assert.Single(disabledHealth.Diagnostics);
        Assert.Equal("pack.disabled", diagnostic.Code);
        Assert.Equal(CapabilityPackDiagnosticSeverity.Info, diagnostic.Severity);
    }

    [Fact]
    public async Task GetHealthAsync_ReportsKernelCompositionAndModelCapabilities()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new HealthModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("health"))
            .BuildAsync();

        IAgentKernelDiagnostics diagnostics = kernel;
        AgentKernelHealth health = await diagnostics.GetHealthAsync();

        Assert.Equal(AgentKernelHealthStatus.Healthy, health.Status);
        Assert.Equal("health-provider", health.ModelCapabilities.ProviderName);
        Assert.Equal("health-model", health.ModelCapabilities.ModelName);
        Assert.True(health.ModelCapabilities.SupportsToolCalling);
        Assert.Contains(health.Components, component =>
            component.ComponentId == AgentKernelComponentIds.ConversationStore &&
            component.Status == AgentKernelComponentHealthStatus.Healthy &&
            component.Required);
        Assert.Contains(health.Components, component =>
            component.ComponentId == AgentKernelComponentIds.ModelInvocationAuditStore &&
            component.Status == AgentKernelComponentHealthStatus.Healthy &&
            !component.Required);
        Assert.Contains(health.Components, component =>
            component.ComponentId == AgentKernelComponentIds.MemoryIngestionPipeline &&
            component.Status == AgentKernelComponentHealthStatus.Disabled &&
            !component.Required);
        Assert.Single(health.CapabilityPacks);
        Assert.Equal("1", health.Metadata?[AgentKernelDiagnosticsMetadataKeys.CapabilityPackCount]);
    }

    [Fact]
    public async Task GetHealthAsync_ReturnsWarningWhenCapabilityPackHasWarnings()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new HealthModelClient())
            .AddCapabilityPack(CreatePack("routed"), new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("warning"))
            .BuildAsync();

        IAgentKernelDiagnostics diagnostics = kernel;
        AgentKernelHealth health = await diagnostics.GetHealthAsync();

        Assert.Equal(AgentKernelHealthStatus.Warning, health.Status);
        CapabilityPackHealth packHealth = Assert.Single(
            health.CapabilityPacks,
            pack => pack.PackId == "warning");
        Assert.Equal(CapabilityPackHealthStatus.Warning, packHealth.Status);
        Assert.Contains(packHealth.Diagnostics, diagnostic => diagnostic.Code == "tool.executor.missing");
        AgentKernelHostReadinessReport defaultReadiness = await diagnostics.AssessHostReadinessAsync(new[]
        {
            AgentKernelHostFeatureIds.RuntimeRun
        });
        Assert.True(defaultReadiness.IsReady);
        Assert.Equal(AgentKernelHealthStatus.Warning, defaultReadiness.Health.Status);
        Assert.Empty(defaultReadiness.Issues);
        AgentKernelHostReadinessIssue defaultWarning = Assert.Single(defaultReadiness.Warnings);
        Assert.Equal(AgentKernelHostReadinessIssueCodes.HealthWarning, defaultWarning.Code);
        Assert.Equal(AgentKernelHostReadinessSeverity.Warning, defaultWarning.Severity);
        AgentKernelHostReadinessReport strictHealthReadiness = await diagnostics.AssessHostReadinessAsync(
            new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun
            },
            new AgentKernelHostReadinessOptions(TreatHealthWarningAsNotReady: true));
        Assert.False(strictHealthReadiness.IsReady);
        AgentKernelHostReadinessIssue warningIssue = Assert.Single(strictHealthReadiness.Issues);
        Assert.Equal(AgentKernelHostReadinessIssueCodes.HealthWarning, warningIssue.Code);
        Assert.Equal(AgentKernelHostReadinessSeverity.Error, warningIssue.Severity);
        Assert.Empty(strictHealthReadiness.Warnings);
    }

    [Fact]
    public async Task GetDescriptorAsync_ReportsKernelCapabilitiesToolsAndDiagnostics()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new HealthModelClient())
            .WithToolExecutor(new FakeToolExecutor())
            .AddCapabilityPack(CreatePack("descriptor"))
            .AddCapabilityPack(CreatePack("descriptor.disabled", isEnabled: false))
            .BuildAsync();

        IAgentKernelDiagnostics diagnostics = kernel;
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync();

        Assert.Equal("AgentKernel.Next", descriptor.KernelName);
        Assert.Equal("health-provider", descriptor.ModelCapabilities.ProviderName);
        Assert.Equal("health-model", descriptor.ModelCapabilities.ModelName);
        Assert.True(descriptor.HostCapabilities.SupportsRun);
        Assert.True(descriptor.HostCapabilities.SupportsRunPreflight);
        Assert.True(descriptor.HostCapabilities.SupportsSafeRun);
        Assert.True(descriptor.HostCapabilities.SupportsSafeStreamingRun);
        Assert.True(descriptor.HostCapabilities.SupportsToolUsePreflight);
        Assert.True(descriptor.HostCapabilities.SupportsHostTurnInput);
        Assert.True(descriptor.HostCapabilities.SupportsEventStreaming);
        Assert.True(descriptor.HostCapabilities.SupportsModelTokenStreaming);
        Assert.True(descriptor.HostCapabilities.SupportsApprovalResume);
        Assert.True(descriptor.HostCapabilities.SupportsApprovalResumePreflight);
        Assert.True(descriptor.HostCapabilities.SupportsSafeApprovalResume);
        Assert.True(descriptor.HostCapabilities.SupportsSafeStreamingApprovalResume);
        Assert.True(descriptor.HostCapabilities.SupportsRunControl);
        Assert.True(descriptor.HostCapabilities.SupportsRunControlPreflight);
        Assert.True(descriptor.HostCapabilities.SupportsSafeRunControl);
        Assert.True(descriptor.HostCapabilities.SupportsBackgroundJobs);
        Assert.True(descriptor.HostCapabilities.SupportsBackgroundJobSubmissionPreflight);
        Assert.True(descriptor.HostCapabilities.SupportsBackgroundJobControlPreflight);
        Assert.True(descriptor.HostCapabilities.SupportsSafeBackgroundJobSubmission);
        Assert.True(descriptor.HostCapabilities.SupportsSafeBackgroundJobControl);
        Assert.True(descriptor.HostCapabilities.SupportsModelRequestPreflight);
        Assert.True(descriptor.HostCapabilities.SupportsSnapshots);
        Assert.True(descriptor.HostCapabilities.SupportsTimelines);
        Assert.True(descriptor.HostCapabilities.SupportsArtifacts);
        Assert.False(descriptor.HostCapabilities.SupportsMemoryDocuments);
        Assert.True(descriptor.HostCapabilities.SupportsToolExecutionAudit);
        Assert.True(descriptor.HostCapabilities.SupportsModelInvocationAudit);
        Assert.True(descriptor.HostCapabilities.SupportsOrchestrationEvents);
        Assert.True(descriptor.HostCapabilities.SupportsHostAttachments);
        Assert.False(descriptor.HostCapabilities.SupportsMemoryIngestion);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeRun &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.SafeFeatureId] == AgentKernelHostFeatureIds.RuntimeSafeRun);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeRunPreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeRun &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeRun &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeRunPreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeStreamingRun &&
            feature.Category == AgentKernelHostFeatureCategories.Streaming &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeEventStreaming &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeRunPreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.ToolUsePreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Tool &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeEventStreaming &&
            feature.Category == AgentKernelHostFeatureCategories.Streaming &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.SafeFeatureId] == AgentKernelHostFeatureIds.RuntimeSafeStreamingRun);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeApprovalResume &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.SafeFeatureId] == AgentKernelHostFeatureIds.RuntimeSafeApprovalResume);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeRunControl &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.SafeFeatureId] == AgentKernelHostFeatureIds.RuntimeSafeRunControl);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeBackgroundJobs &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.SafeFeatureId] == AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeBackgroundJobs &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobControl &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeBackgroundJobs &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeApprovalResume &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeApprovalResume &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeStreamingApprovalResume &&
            feature.Category == AgentKernelHostFeatureCategories.Streaming &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeApprovalResume &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeRunControlPreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeRunControl &&
            feature.Category == AgentKernelHostFeatureCategories.Runtime &&
            feature.IsSupported &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.DirectFeatureId] == AgentKernelHostFeatureIds.RuntimeRunControl &&
            feature.Metadata?[AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] == AgentKernelHostFeatureIds.RuntimeRunControlPreflight);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.ModelRequestPreflight &&
            feature.Category == AgentKernelHostFeatureCategories.Model &&
            feature.IsSupported);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.MemoryDocuments &&
            !feature.IsSupported &&
            feature.DisabledReason is not null);
        Assert.Contains(descriptor.HostFeatures, feature =>
            feature.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            !feature.IsSupported &&
            feature.DisabledReason is not null);
        Assert.True(descriptor.TryGetHostFeature(
            AgentKernelHostFeatureIds.RuntimeRun,
            out AgentKernelHostFeature? runFeature));
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, runFeature!.FeatureId);
        Assert.True(descriptor.TryGetSupportedHostFeature(
            AgentKernelHostFeatureIds.RuntimeRun,
            out AgentKernelHostFeature? supportedRunFeature));
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, supportedRunFeature!.FeatureId);
        Assert.True(descriptor.TryGetSafeHostFeature(
            AgentKernelHostFeatureIds.RuntimeRun,
            out AgentKernelHostFeature? safeRunFeature));
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeSafeRun, safeRunFeature!.FeatureId);
        Assert.True(descriptor.TryGetDirectHostFeature(
            AgentKernelHostFeatureIds.RuntimeSafeRun,
            out AgentKernelHostFeature? directRunFeature));
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, directRunFeature!.FeatureId);
        Assert.True(descriptor.TryGetPreflightHostFeature(
            AgentKernelHostFeatureIds.RuntimeSafeRun,
            out AgentKernelHostFeature? runPreflightFeature));
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRunPreflight, runPreflightFeature!.FeatureId);
        Assert.False(descriptor.TryGetSafeHostFeature(
            AgentKernelHostFeatureIds.MemoryIngestion,
            out AgentKernelHostFeature? missingSafeFeature));
        Assert.Null(missingSafeFeature);
        AgentKernelHostFeatureRoute runRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.RuntimeRun);
        Assert.True(runRoute.CanInvoke);
        Assert.True(runRoute.UsesSafeFeature);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, runRoute.RequestedFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeSafeRun, runRoute.InvocationFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, runRoute.DirectFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRunPreflight, runRoute.PreflightFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.ReadySafe, runRoute.Code);
        AgentKernelHostFeatureRoute strictRunRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.RuntimeRun,
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.True(strictRunRoute.CanInvoke);
        Assert.True(strictRunRoute.UsesSafeFeature);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeSafeRun, strictRunRoute.InvocationFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.ReadySafe, strictRunRoute.Code);
        AgentKernelHostFeatureRoute strictPreflightRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.ModelRequestPreflight,
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(strictPreflightRoute.CanInvoke);
        Assert.NotNull(strictPreflightRoute.RequestedFeature);
        Assert.Null(strictPreflightRoute.InvocationFeature);
        Assert.Contains("requires a supported safe feature", strictPreflightRoute.Message);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.SafeFeatureRequired, strictPreflightRoute.Code);
        AgentKernelHostFeatureRoute directRunRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.RuntimeRun,
            preferSafeFeature: false);
        Assert.True(directRunRoute.CanInvoke);
        Assert.False(directRunRoute.UsesSafeFeature);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, directRunRoute.InvocationFeature?.FeatureId);
        Assert.Null(directRunRoute.PreflightFeature);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.ReadyDirect, directRunRoute.Code);
        AgentKernelHostFeatureRoute safeRunRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.RuntimeSafeRun);
        Assert.True(safeRunRoute.CanInvoke);
        Assert.True(safeRunRoute.UsesSafeFeature);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeSafeRun, safeRunRoute.InvocationFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRun, safeRunRoute.DirectFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeRunPreflight, safeRunRoute.PreflightFeature?.FeatureId);
        AgentKernelHostFeatureRoute strictSafeRunRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.RuntimeSafeRun,
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.True(strictSafeRunRoute.CanInvoke);
        Assert.True(strictSafeRunRoute.UsesSafeFeature);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.ReadySafe, strictSafeRunRoute.Code);
        AgentKernelHostFeatureRoute disabledRoute = descriptor.SelectHostFeatureRoute(
            AgentKernelHostFeatureIds.MemoryIngestion);
        Assert.False(disabledRoute.CanInvoke);
        Assert.NotNull(disabledRoute.RequestedFeature);
        Assert.Null(disabledRoute.InvocationFeature);
        Assert.NotNull(disabledRoute.Message);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.FeatureUnsupported, disabledRoute.Code);
        AgentKernelHostFeatureRoute missingRoute = descriptor.SelectHostFeatureRoute("future.unknown");
        Assert.False(missingRoute.CanInvoke);
        Assert.Null(missingRoute.RequestedFeature);
        Assert.NotNull(missingRoute.Message);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.FeatureMissing, missingRoute.Code);
        AgentKernelHostFeatureRoute invalidRoute = descriptor.SelectHostFeatureRoute(" ");
        Assert.False(invalidRoute.CanInvoke);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.InvalidFeatureId, invalidRoute.Code);
        AgentKernelHostFeatureRoute diagnosticsRoute = await diagnostics.SelectHostFeatureRouteAsync(
            AgentKernelHostFeatureIds.RuntimeRun);
        Assert.True(diagnosticsRoute.CanInvoke);
        Assert.Equal(AgentKernelHostFeatureIds.RuntimeSafeRun, diagnosticsRoute.InvocationFeature?.FeatureId);
        Assert.Equal(AgentKernelHostFeatureRouteCodes.ReadySafe, diagnosticsRoute.Code);
        AgentKernelHostFeatureRoute diagnosticsStrictRoute = await diagnostics.SelectHostFeatureRouteAsync(
            AgentKernelHostFeatureIds.ModelRequestPreflight,
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(diagnosticsStrictRoute.CanInvoke);
        IReadOnlyList<AgentKernelHostFeatureRoute> routes = descriptor.SelectHostFeatureRoutes(new[]
        {
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.RuntimeSafeRun,
            AgentKernelHostFeatureIds.MemoryIngestion,
            "future.unknown"
        });
        Assert.Equal(4, routes.Count);
        Assert.Contains(routes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.RuntimeRun &&
            route.CanInvoke &&
            route.InvocationFeature?.FeatureId == AgentKernelHostFeatureIds.RuntimeSafeRun);
        Assert.Contains(routes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.RuntimeSafeRun &&
            route.CanInvoke &&
            route.DirectFeature?.FeatureId == AgentKernelHostFeatureIds.RuntimeRun);
        Assert.Contains(routes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            !route.CanInvoke);
        Assert.Contains(routes, route =>
            route.RequestedFeatureId == "future.unknown" &&
            !route.CanInvoke);
        IReadOnlyList<AgentKernelHostFeatureRoute> diagnosticsRoutes = await diagnostics.SelectHostFeatureRoutesAsync(
            new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.RuntimeSafeRun
            });
        Assert.Equal(2, diagnosticsRoutes.Count);
        Assert.All(diagnosticsRoutes, route => Assert.True(route.CanInvoke));
        IReadOnlyList<AgentKernelHostFeatureRoute> strictRoutes = descriptor.SelectHostFeatureRoutes(
            new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.ModelRequestPreflight
            },
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.Equal(2, strictRoutes.Count);
        Assert.Contains(strictRoutes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.RuntimeRun &&
            route.CanInvoke &&
            route.UsesSafeFeature);
        Assert.Contains(strictRoutes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.ModelRequestPreflight &&
            !route.CanInvoke);
        AgentKernelHostFeatureRoutingReport routingReport = descriptor.PlanHostFeatureRoutes(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.MemoryIngestion),
            new AgentKernelHostFeatureRequirement("future.optional", Required: false)
        });
        Assert.False(routingReport.CanInvokeRequiredFeatures);
        Assert.Equal(3, routingReport.Routes.Count);
        AgentKernelHostFeatureRoute requiredUnavailableRoute = Assert.Single(
            routingReport.UnavailableRequiredRoutes);
        Assert.Equal(AgentKernelHostFeatureIds.MemoryIngestion, requiredUnavailableRoute.RequestedFeatureId);
        AgentKernelHostFeatureRoute optionalUnavailableRoute = Assert.Single(
            routingReport.UnavailableOptionalRoutes);
        Assert.Equal("future.optional", optionalUnavailableRoute.RequestedFeatureId);
        AgentKernelHostFeatureRoutingReport routingFromIdsReport = descriptor.PlanHostFeatureRoutes(new[]
        {
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.MemoryIngestion
        });
        Assert.False(routingFromIdsReport.CanInvokeRequiredFeatures);
        Assert.Equal(2, routingFromIdsReport.Routes.Count);
        Assert.Contains(routingFromIdsReport.UnavailableRequiredRoutes, route =>
            route.RequestedFeatureId == AgentKernelHostFeatureIds.MemoryIngestion);
        AgentKernelHostFeatureRoutingReport diagnosticsRoutingReport = await diagnostics.PlanHostFeatureRoutesAsync(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRun)
        });
        Assert.True(diagnosticsRoutingReport.CanInvokeRequiredFeatures);
        Assert.Empty(diagnosticsRoutingReport.UnavailableRequiredRoutes);
        Assert.Equal(2, diagnosticsRoutingReport.Routes.Count);
        AgentKernelHostFeatureRoutingReport diagnosticsRoutingFromIdsReport =
            await diagnostics.PlanHostFeatureRoutesAsync(new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.RuntimeSafeRun
            });
        Assert.True(diagnosticsRoutingFromIdsReport.CanInvokeRequiredFeatures);
        Assert.Equal(2, diagnosticsRoutingFromIdsReport.Routes.Count);
        AgentKernelHostReadinessReport readyReport = await diagnostics.AssessHostReadinessAsync(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRun)
        });
        Assert.True(readyReport.IsReady);
        Assert.Equal(AgentKernelHealthStatus.Healthy, readyReport.Health.Status);
        Assert.True(readyReport.Compatibility.IsCompatible);
        Assert.True(readyReport.Routing.CanInvokeRequiredFeatures);
        Assert.Equal("AgentKernel.Next", readyReport.Descriptor.KernelName);
        Assert.Empty(readyReport.Issues);
        Assert.Equal(2, readyReport.Requirements.Count);
        Assert.All(readyReport.Requirements, requirement => Assert.True(requirement.Required));
        Assert.True(readyReport.EvaluatedAtUtc > DateTimeOffset.MinValue);
        Assert.NotNull(readyReport.Options);
        Assert.False(readyReport.Options.TreatHealthWarningAsNotReady);
        Assert.False(readyReport.Options.EffectiveRouteOptions.RequireSafeFeature);
        AgentKernelHostReadinessReport readyFromIdsReport = await diagnostics.AssessHostReadinessAsync(new[]
        {
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.RuntimeSafeRun
        });
        Assert.True(readyFromIdsReport.IsReady);
        Assert.Empty(readyFromIdsReport.Issues);
        Assert.Empty(readyFromIdsReport.Warnings);
        Assert.Equal(2, readyFromIdsReport.Requirements.Count);
        Assert.All(readyFromIdsReport.Requirements, requirement => Assert.True(requirement.Required));
        AgentKernelHostReadinessReport readyWithOptionalWarningReport = await diagnostics.AssessHostReadinessAsync(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement("future.optional", Required: false)
        });
        Assert.True(readyWithOptionalWarningReport.IsReady);
        Assert.Empty(readyWithOptionalWarningReport.Issues);
        Assert.Contains(readyWithOptionalWarningReport.Requirements, requirement =>
            requirement.FeatureId == "future.optional" &&
            !requirement.Required);
        Assert.Contains(readyWithOptionalWarningReport.Warnings, warning =>
            warning.Code == AgentKernelHostReadinessIssueCodes.OptionalFeatureIncompatible &&
            warning.FeatureId == "future.optional" &&
            warning.Severity == AgentKernelHostReadinessSeverity.Warning);
        Assert.Contains(readyWithOptionalWarningReport.Warnings, warning =>
            warning.Code == AgentKernelHostReadinessIssueCodes.OptionalRouteUnavailable &&
            warning.FeatureId == "future.optional" &&
            warning.Severity == AgentKernelHostReadinessSeverity.Warning);
        AgentKernelHostReadinessReport notReadyReport = await diagnostics.AssessHostReadinessAsync(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.MemoryIngestion)
        });
        Assert.False(notReadyReport.IsReady);
        Assert.False(notReadyReport.Compatibility.IsCompatible);
        Assert.False(notReadyReport.Routing.CanInvokeRequiredFeatures);
        Assert.Contains(notReadyReport.Compatibility.MissingRequiredFeatures, issue =>
            issue.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion);
        Assert.Contains(notReadyReport.Issues, issue =>
            issue.Code == AgentKernelHostReadinessIssueCodes.RequiredFeatureIncompatible &&
            issue.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            issue.Severity == AgentKernelHostReadinessSeverity.Error);
        Assert.Contains(notReadyReport.Issues, issue =>
            issue.Code == AgentKernelHostReadinessIssueCodes.RequiredRouteUnavailable &&
            issue.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            issue.Severity == AgentKernelHostReadinessSeverity.Error);
        AgentKernelHostReadinessReport strictNotReadyReport = await diagnostics.AssessHostReadinessAsync(
            new[]
            {
                new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
                new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.ModelRequestPreflight)
            },
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(strictNotReadyReport.IsReady);
        Assert.True(strictNotReadyReport.Compatibility.IsCompatible);
        Assert.False(strictNotReadyReport.Routing.CanInvokeRequiredFeatures);
        Assert.NotNull(strictNotReadyReport.Options);
        Assert.True(strictNotReadyReport.Options.RouteOptions?.RequireSafeFeature);
        Assert.True(strictNotReadyReport.Options.EffectiveRouteOptions.RequireSafeFeature);
        AgentKernelHostReadinessIssue strictReadinessIssue = Assert.Single(strictNotReadyReport.Issues);
        Assert.Equal(AgentKernelHostReadinessIssueCodes.RequiredRouteUnavailable, strictReadinessIssue.Code);
        Assert.Equal(AgentKernelHostFeatureIds.ModelRequestPreflight, strictReadinessIssue.FeatureId);
        Assert.Equal(AgentKernelHostReadinessSeverity.Error, strictReadinessIssue.Severity);
        AgentKernelHostReadinessReport strictNotReadyFromIdsReport = await diagnostics.AssessHostReadinessAsync(
            new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.ModelRequestPreflight
            },
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(strictNotReadyFromIdsReport.IsReady);
        Assert.Contains(strictNotReadyFromIdsReport.Issues, issue =>
            issue.Code == AgentKernelHostReadinessIssueCodes.RequiredRouteUnavailable &&
            issue.FeatureId == AgentKernelHostFeatureIds.ModelRequestPreflight);
        AgentKernelHostFeatureRoutingReport strictRoutingReport = descriptor.PlanHostFeatureRoutes(
            new[]
            {
                new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
                new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.ModelRequestPreflight)
            },
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(strictRoutingReport.CanInvokeRequiredFeatures);
        AgentKernelHostFeatureRoute strictUnavailableRoute = Assert.Single(
            strictRoutingReport.UnavailableRequiredRoutes);
        Assert.Equal(AgentKernelHostFeatureIds.ModelRequestPreflight, strictUnavailableRoute.RequestedFeatureId);
        AgentKernelHostFeatureRoutingReport strictRoutingFromIdsReport = descriptor.PlanHostFeatureRoutes(
            new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.ModelRequestPreflight
            },
            new AgentKernelHostFeatureRouteOptions(RequireSafeFeature: true));
        Assert.False(strictRoutingFromIdsReport.CanInvokeRequiredFeatures);
        AgentKernelHostCompatibilityReport compatibility = descriptor.CheckHostCompatibility(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRunPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeStreamingRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.ToolUsePreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeApprovalResume),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeStreamingApprovalResume),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRunControlPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRunControl),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobControl),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobs),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.MemoryIngestion),
            new AgentKernelHostFeatureRequirement("future.experimental-feature", Required: false)
        });
        Assert.False(compatibility.IsCompatible);
        Assert.Contains(compatibility.MissingRequiredFeatures, issue =>
            issue.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            issue.Required &&
            issue.Code == AgentKernelHostCompatibilityIssueCodes.FeatureUnsupported);
        Assert.Contains(compatibility.MissingOptionalFeatures, issue =>
            issue.FeatureId == "future.experimental-feature" &&
            !issue.Required &&
            issue.Code == AgentKernelHostCompatibilityIssueCodes.FeatureMissing);
        AgentKernelHostCompatibilityReport compatibilityFromIds = descriptor.CheckHostCompatibility(new[]
        {
            AgentKernelHostFeatureIds.RuntimeRun,
            AgentKernelHostFeatureIds.MemoryIngestion
        });
        Assert.False(compatibilityFromIds.IsCompatible);
        Assert.Contains(compatibilityFromIds.MissingRequiredFeatures, issue =>
            issue.FeatureId == AgentKernelHostFeatureIds.MemoryIngestion &&
            issue.Code == AgentKernelHostCompatibilityIssueCodes.FeatureUnsupported);
        AgentKernelHostCompatibilityReport compatibilityFromDiagnostics = await diagnostics.CheckHostCompatibilityAsync(new[]
        {
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRunPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeStreamingRun),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.ToolUsePreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeApprovalResume),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeStreamingApprovalResume),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeRunControlPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeRunControl),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobControl),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.RuntimeBackgroundJobs),
            new AgentKernelHostFeatureRequirement(AgentKernelHostFeatureIds.ModelRequestPreflight)
        });
        AgentKernelHostCompatibilityReport compatibilityFromDiagnosticsIds =
            await diagnostics.CheckHostCompatibilityAsync(new[]
            {
                AgentKernelHostFeatureIds.RuntimeRun,
                AgentKernelHostFeatureIds.RuntimeSafeRun
            });
        Assert.True(compatibilityFromDiagnostics.IsCompatible);
        Assert.True(compatibilityFromDiagnosticsIds.IsCompatible);
        Assert.Empty(compatibilityFromDiagnostics.MissingRequiredFeatures);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsRunSummaries);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsRunSnapshots);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsRunTimelines);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsApprovals);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsArtifacts);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsToolExecutionAudit);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsModelInvocationAudit);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsOrchestrationEvents);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsMemoryAccessAudit);
        Assert.True(descriptor.DiagnosticCapabilities.SupportsRunJobs);
        Assert.False(descriptor.DiagnosticCapabilities.SupportsMemoryIngestion);
        CapabilityDefinition capability = Assert.Single(descriptor.Capabilities);
        Assert.Equal("descriptor.capability", capability.CapabilityId);
        ToolDefinition tool = Assert.Single(descriptor.Tools);
        Assert.Equal("descriptor.tool", tool.ToolId);
        Assert.Contains(descriptor.CapabilityPacks, pack => pack.PackId == "descriptor.disabled" && pack.Status == CapabilityPackHealthStatus.Disabled);
        Assert.Equal("1", descriptor.Metadata?[AgentKernelDiagnosticsMetadataKeys.CapabilityCount]);
        Assert.Equal("1", descriptor.Metadata?[AgentKernelDiagnosticsMetadataKeys.ToolCount]);
    }

    [Fact]
    public async Task AgentKernel_ImplementsHostFacadeForRunQueriesAndDiagnostics()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "host facade ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        IAgentKernelHost host = kernel;

        AgentRunResult result = await host.RunAsync(
            AgentProfile.CreateBasic("agent-host-facade", "Host Facade", "Test agent."),
            new AgentHostTurnInput(
                "session-host-facade",
                "hello",
                "thread-host-facade"));
        AgentKernelDescriptor descriptor = await host.GetDescriptorAsync();
        SessionDescriptor? restoredSession = await host.GetSessionAsync(result.Session.SessionId);
        IReadOnlyList<ConversationThread> threads = await host.QueryThreadsAsync(
            new ConversationThreadQuery(SessionId: result.Session.SessionId));
        IReadOnlyList<ModelInvocationRecord> modelInvocations = await host.QueryModelInvocationsAsync(
            new ModelInvocationAuditQuery(ThreadId: result.Thread.ThreadId));
        ApprovalContinuation? missingContinuation = await host.GetApprovalContinuationAsync("approval-missing");

        Assert.True(result.IsCompleted);
        Assert.Equal("host facade ready", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal("AgentKernel.Next", descriptor.KernelName);
        Assert.Equal(result.Session.SessionId, restoredSession?.SessionId);
        Assert.Equal(result.Thread.ThreadId, Assert.Single(threads).ThreadId);
        Assert.Single(modelInvocations);
        Assert.Null(missingContinuation);
    }

    [Fact]
    public async Task AgentKernel_CanBeConsumedThroughNarrowHostFacades()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "narrow facade ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        IAgentKernelRuns runs = kernel;
        IAgentKernelQueries queries = kernel;
        IAgentKernelControl control = kernel;
        IAgentKernelDiagnostics diagnostics = kernel;

        AgentRunResult result = await runs.RunAsync(
            AgentProfile.CreateBasic("agent-narrow-facade", "Narrow Facade", "Test agent."),
            new AgentRunRequest(
                "session-narrow-facade",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                "thread-narrow-facade"));
        IReadOnlyList<MultimodalMessage> messages = await queries.GetThreadMessagesAsync(result.Thread.ThreadId);
        AgentRunControlSignal signal = await control.RequestRunSuspendAsync(
            result.Thread.ThreadId,
            result.Session.SessionId,
            result.Thread.AgentId,
            "pause");
        AgentKernelHealth health = await diagnostics.GetHealthAsync();

        Assert.True(result.IsCompleted);
        Assert.Equal(2, messages.Count);
        Assert.Equal(AgentRunControlSignalKind.Suspend, signal.Kind);
        Assert.Equal(AgentKernelHealthStatus.Healthy, health.Status);
    }

    [Fact]
    public async Task AgentKernel_CanSubmitAndQueryJobsThroughHostJobFacade()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "job facade ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        IAgentKernelJobs jobs = kernel;
        AgentProfile agent = AgentProfile.CreateBasic("agent-job-facade", "Job Facade", "Test agent.");

        AgentRunJobSubmissionPreflightResult preflight = await jobs.PreflightSubmitRunAsync(
            agent,
            new AgentHostTurnInput(
                "session-job-facade",
                "hello",
                "thread-job-facade"));
        AgentRunJobDescriptor submitted = await jobs.SubmitRunAsync(
            agent,
            new AgentHostTurnInput(
                "session-job-facade",
                "hello",
                "thread-job-facade"));
        AgentRunJobSubmissionResult safeSubmitted = await jobs.TrySubmitRunAsync(
            agent,
            new AgentHostTurnInput(
                "session-job-facade",
                "hello safely",
                "thread-job-facade-safe"));
        AgentRunJobDescriptor? loaded = await jobs.GetJobAsync(submitted.JobId);
        AgentRunJobDescriptor? safeLoaded = await jobs.GetJobAsync(safeSubmitted.Job?.JobId ?? string.Empty);
        IReadOnlyList<AgentRunJobDescriptor> queried = await jobs.QueryJobsAsync(
            new AgentRunJobQuery(
                SessionId: "session-job-facade",
                ThreadId: "thread-job-facade"));
        IReadOnlyList<AgentRunJobDescriptor> safeQueried = await jobs.QueryJobsAsync(
            new AgentRunJobQuery(
                SessionId: "session-job-facade",
                ThreadId: "thread-job-facade-safe"));

        Assert.True(preflight.CanSubmit);
        Assert.True(preflight.SupportsJobSubmission);
        Assert.NotNull(preflight.RunPreflight);
        Assert.True(preflight.RunPreflight.CanRun);
        Assert.True(safeSubmitted.IsSubmitted);
        Assert.True(safeSubmitted.Preflight.CanSubmit);
        Assert.Equal(AgentRunJobStatus.Queued, safeSubmitted.Job?.Status);
        Assert.Equal(AgentRunJobStatus.Queued, submitted.Status);
        Assert.Equal(submitted.JobId, loaded?.JobId);
        Assert.Equal(safeSubmitted.Job?.JobId, safeLoaded?.JobId);
        Assert.Equal(submitted.JobId, Assert.Single(queried).JobId);
        Assert.Equal(safeSubmitted.Job?.JobId, Assert.Single(safeQueried).JobId);
    }

    [Fact]
    public async Task PreflightSubmitRunAsync_ReturnsIssueWhenJobRunnerIsMissing()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithApprovalStore(new InMemoryApprovalStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = AgentProfile.CreateBasic("agent-job-missing", "Job Missing", "Test agent.");

        AgentRunJobSubmissionPreflightResult preflight = await kernel.PreflightSubmitRunAsync(
            agent,
            new AgentRunRequest(
                "session-job-missing",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                "thread-job-missing"));
        AgentRunJobSubmissionResult safeSubmit = await kernel.TrySubmitRunAsync(
            agent,
            new AgentRunRequest(
                "session-job-missing",
                MultimodalMessageFactory.Text(MessageRole.User, "hello"),
                "thread-job-missing-safe"));

        Assert.False(preflight.CanSubmit);
        Assert.False(preflight.SupportsJobSubmission);
        Assert.NotNull(preflight.RunPreflight);
        Assert.True(preflight.RunPreflight.CanRun);
        Assert.Contains(preflight.Issues!, issue =>
            issue.Code == AgentRunJobSubmissionPreflightIssueCodes.JobRunnerNotConfigured);
        Assert.False(safeSubmit.IsSubmitted);
        Assert.Null(safeSubmit.Job);
        Assert.Contains(safeSubmit.Preflight.Issues!, issue =>
            issue.Code == AgentRunJobSubmissionPreflightIssueCodes.JobRunnerNotConfigured);
    }

    [Fact]
    public async Task BuildAsync_UsesFallbackToolExecutorWhenNoRouteMatches()
    {
        CapturingToolExecutor fallbackExecutor = new("fallback-ok");
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore())
            .WithThreadStateStore(new InMemoryThreadStateStore())
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "using fallback"),
                    new[]
                    {
                        new ToolCall("call-fallback", "fallback.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(fallbackExecutor)
            .WithApprovalStore(new InMemoryApprovalStore())
            .AddCapabilityPack(CreatePack("fallback"))
            .AddToolExecutor("other.tool", new CapturingToolExecutor("other-ok"))
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-router-fallback", "Router Fallback", "fallback"),
            new AgentRunRequest(
                "session-router-fallback",
                MultimodalMessageFactory.Text(MessageRole.User, "run fallback")));

        Assert.True(result.IsCompleted);
        ToolResult toolResult = Assert.Single(result.ToolResults);
        Assert.Equal("fallback-ok", toolResult.Output);
        Assert.Equal(1, fallbackExecutor.CallCount);
    }

    [Fact]
    public async Task ToolExecutorRouter_ReturnsUnsupportedWhenNoRouteMatches()
    {
        ToolExecutorRouter router = new(new Dictionary<string, IToolExecutor>());

        ToolResult result = await router.ExecuteAsync(
            new ToolCall("call-missing", "missing.tool", "{}"),
            CreateExecutionContext());

        Assert.False(result.Success);
        Assert.Equal(ToolExecutionFailureKind.Unsupported, result.FailureKind);
        Assert.Contains("No tool executor was registered", result.Error);
    }

    [Fact]
    public async Task BuildAsync_ConfiguresRuntimeStoreBundle()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "bundled"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-runtime-store", "Runtime Store", "Test agent."),
            new AgentRunRequest(
                "session-runtime-store",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        Assert.True(result.IsCompleted);
        Assert.Equal("bundled", result.AssistantMessage?.GetPrimaryText());
        Assert.NotNull(kernel.JobRunner);
        Assert.NotNull(kernel.JobScheduler);
        IReadOnlyList<ModelInvocationRecord> modelRecords = await kernel.QueryModelInvocationsAsync(
            new ModelInvocationAuditQuery(ThreadId: result.Thread.ThreadId));
        ModelInvocationRecord modelRecord = Assert.Single(modelRecords);
        ModelInvocationRecord? restoredModelRecord = await kernel.GetModelInvocationAsync(modelRecord.RecordId);
        Assert.True(modelRecord.Success);
        Assert.Equal(ModelInvocationKind.Completion, modelRecord.Kind);
        Assert.Equal(modelRecord.RecordId, restoredModelRecord?.RecordId);
    }

    [Fact]
    public async Task ThreadReadMethods_UseConfiguredConversationAndThreadStores()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "hello from thread"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-thread-read", "Thread Read", "Test agent."),
            new AgentRunRequest(
                "session-thread-read",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        IReadOnlyList<SessionDescriptor> queriedSessions = await kernel.QuerySessionsAsync(
            new SessionQuery(AgentId: "agent-thread-read"));
        ConversationThread? restoredThread = await kernel.GetThreadAsync(result.Thread.ThreadId);
        IReadOnlyList<ConversationThread> queriedThreads = await kernel.QueryThreadsAsync(
            new ConversationThreadQuery(
                SessionId: result.Session.SessionId,
                AgentId: "agent-thread-read",
                Status: ConversationThreadStatus.Completed));
        IReadOnlyList<AgentRunSummary> runSummaries = await kernel.QueryRunSummariesAsync(
            new AgentRunSummaryQuery(
                SessionId: result.Session.SessionId,
                AgentId: "agent-thread-read",
                Status: ConversationThreadStatus.Completed));
        IReadOnlyList<MultimodalMessage> messages = await kernel.GetThreadMessagesAsync(result.Thread.ThreadId, 10);
        WorkflowCheckpoint? latestCheckpoint = await kernel.GetLatestCheckpointAsync(result.Thread.ThreadId);
        WorkflowCheckpoint? restoredCheckpoint = latestCheckpoint is null
            ? null
            : await kernel.GetCheckpointAsync(latestCheckpoint.CheckpointId);

        Assert.NotNull(kernel.ConversationStore);
        Assert.NotNull(kernel.ThreadStateStore);
        SessionDescriptor? restoredSession = await kernel.GetSessionAsync(result.Session.SessionId);
        Assert.Equal(result.Session.SessionId, Assert.Single(queriedSessions).SessionId);
        Assert.Equal(result.Session.SessionId, restoredSession?.SessionId);
        Assert.Equal(result.Thread.ThreadId, restoredThread?.ThreadId);
        Assert.Equal(result.Thread.ThreadId, Assert.Single(queriedThreads).ThreadId);
        AgentRunSummary runSummary = Assert.Single(runSummaries);
        Assert.Equal(result.Thread.ThreadId, runSummary.Thread.ThreadId);
        Assert.Equal(WorkflowCheckpointKind.Completed, runSummary.LatestCheckpoint?.Kind);
        Assert.Null(runSummary.PendingControlSignal);
        Assert.Equal(2, messages.Count);
        Assert.Equal("hello", messages[0].GetPrimaryText());
        Assert.Equal("hello from thread", messages[1].GetPrimaryText());
        Assert.Equal(WorkflowCheckpointKind.Completed, latestCheckpoint?.Kind);
        Assert.Equal(latestCheckpoint?.CheckpointId, restoredCheckpoint?.CheckpointId);
    }

    [Fact]
    public async Task QueryToolExecutionsAsync_UsesConfiguredAuditStore()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "using tool"),
                    new[]
                    {
                        new ToolCall("call-audit", "audit.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "done"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePack("audit"), new FakeToolExecutor())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            CreateAgentForPack("agent-tool-audit", "Tool Audit", "audit"),
            new AgentRunRequest(
                "session-tool-audit",
                MultimodalMessageFactory.Text(MessageRole.User, "run audit tool")));

        IReadOnlyList<ToolExecutionRecord> records = await kernel.QueryToolExecutionsAsync(
            new ToolExecutionAuditQuery(
                ThreadId: result.Thread.ThreadId,
                Code: ToolExecutionResultCodes.Succeeded));

        Assert.NotNull(kernel.ToolExecutionAuditStore);
        ToolExecutionRecord record = Assert.Single(records);
        ToolExecutionRecord? restoredRecord = await kernel.GetToolExecutionAsync(record.RecordId);
        Assert.Equal("audit.tool", record.ToolId);
        Assert.Equal("call-audit", record.CallId);
        Assert.Equal(ToolExecutionResultCodes.Succeeded, record.Code);
        Assert.Equal(record.RecordId, restoredRecord?.RecordId);
    }

    [Fact]
    public async Task ArtifactMethods_UseConfiguredArtifactStore()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        byte[] content = new byte[] { 1, 2, 3, 4 };
        AgentArtifact saved = await kernel.SaveArtifactAsync(
            new AgentArtifactWriteRequest(
                "image",
                "capture.png",
                "image/png",
                SessionId: "session-artifact",
                ThreadId: "thread-artifact",
                AgentId: "agent-artifact"),
            new MemoryStream(content));

        AgentArtifact? restored = await kernel.GetArtifactAsync(saved.ArtifactId);
        IReadOnlyList<AgentArtifact> queried = await kernel.QueryArtifactsAsync(
            new AgentArtifactQuery(ThreadId: "thread-artifact", Kind: "image"));
        await using Stream stream = await kernel.OpenArtifactReadAsync(saved.ArtifactId);
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);

        Assert.NotNull(kernel.ArtifactStore);
        Assert.Equal(saved.ArtifactId, restored?.ArtifactId);
        Assert.Single(queried);
        Assert.Equal(content, buffer.ToArray());
    }

    [Fact]
    public async Task QueryOrchestrationEventsAsync_UsesConfiguredEventStore()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        AgentRunResult result = await kernel.RunAsync(
            AgentProfile.CreateBasic("agent-events", "Events", "Test agent."),
            new AgentRunRequest(
                "session-events",
                MultimodalMessageFactory.Text(MessageRole.User, "hello")));

        IReadOnlyList<OrchestrationEvent> events = await kernel.QueryOrchestrationEventsAsync(
            new OrchestrationEventQuery(ThreadId: result.Thread.ThreadId, Take: 20));
        OrchestrationEvent started = Assert.Single(events, @event => @event.EventType == OrchestrationEventType.Started);
        OrchestrationEvent? restoredStarted = await kernel.GetOrchestrationEventAsync(started.EventId);

        Assert.NotNull(kernel.OrchestrationEventStore);
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.Started);
        Assert.Contains(events, @event => @event.EventType == OrchestrationEventType.Completed);
        Assert.Equal(started.EventId, restoredStarted?.EventId);
    }

    [Fact]
    public async Task RunControlMethods_UseConfiguredRunControlStore()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "ready"),
                    Array.Empty<ToolCall>())
            }))
            .WithToolExecutor(new FakeToolExecutor())
            .BuildAsync();

        AgentRunControlSignal signal = await kernel.RequestRunSuspendAsync(
            "thread-control",
            "session-control",
            "agent-control",
            "pause for user");
        AgentRunControlSignal? latest = await kernel.GetLatestRunControlSignalAsync("thread-control");

        Assert.Equal(signal.SignalId, latest?.SignalId);
        Assert.Equal(AgentRunControlSignalKind.Suspend, latest?.Kind);
        Assert.Equal("pause for user", latest?.Reason);
        Assert.Equal(signal.SignalId, latest?.Metadata?[AgentRunControlMetadataKeys.ControlSignalId]);
        Assert.Equal(AgentRunControlSignalKind.Suspend.ToString(), latest?.Metadata?[AgentRunControlMetadataKeys.ControlSignalKind]);
        Assert.Equal("pause for user", latest?.Metadata?[AgentRunControlMetadataKeys.Reason]);
        Assert.NotNull(latest?.Metadata?[AgentRunControlMetadataKeys.RequestedAtUtc]);

        await kernel.ClearRunControlSignalAsync("thread-control", signal.SignalId);
        Assert.Null(await kernel.GetLatestRunControlSignalAsync("thread-control"));
    }

    [Fact]
    public async Task ApprovalMethods_UseConfiguredApprovalStore()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "need approval"),
                    new[]
                    {
                        new ToolCall("call-approval", "approval.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "continued after rejection"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePack("approval", riskLevel: ToolRiskLevel.High), new FakeToolExecutor())
            .BuildAsync();

        AgentProfile agent = CreateAgentForPack("agent-approval", "Approval", "approval");
        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-approval",
                MultimodalMessageFactory.Text(MessageRole.User, "run risky tool")));

        Assert.NotNull(result.PendingApproval);
        ApprovalRequest pending = result.PendingApproval;
        ApprovalRequest? restored = await kernel.GetApprovalAsync(pending.ApprovalId);
        IReadOnlyList<ApprovalRequest> pendingApprovals = await kernel.QueryApprovalsAsync(
            new ApprovalQuery(
                ThreadId: result.Thread.ThreadId,
                AgentId: agent.AgentId,
                State: ApprovalState.Pending));
        ApprovalResolution? resolution = await kernel.GetApprovalResolutionAsync(pending.ApprovalId);
        ApprovalResumePreflightResult preflight = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(
                agent,
                new ApprovalResumeRequest(
                    result.Session.SessionId,
                    result.Thread.ThreadId,
                    pending.ApprovalId,
                    ApprovalDecisionKind.Approved)));
        ApprovalResumePreflightResult hostPreflight = await kernel.PreflightResumeApprovalAsync(
            new AgentHostApprovalResumePreflightRequest(
                agent,
                new AgentHostApprovalResumeInput(
                    result.Session.SessionId,
                    result.Thread.ThreadId,
                    pending.ApprovalId,
                    ApprovalDecisionKind.Approved,
                    Text: "approved")));

        Assert.NotNull(kernel.ApprovalStore);
        Assert.Equal(pending.ApprovalId, restored?.ApprovalId);
        Assert.Single(pendingApprovals);
        Assert.Null(resolution);
        Assert.True(preflight.CanResume);
        Assert.Equal(pending.ApprovalId, preflight.Approval?.ApprovalId);
        Assert.Equal(result.Thread.ThreadId, preflight.Thread?.ThreadId);
        Assert.True(hostPreflight.CanResume);
        Assert.NotNull(hostPreflight.Request.UserMessage);
        Assert.NotNull(pending.ToolRiskSummary);
        Assert.Equal("approval.tool", pending.ToolRiskSummary?.ToolId);
        Assert.Equal(ToolPolicyDecisionCodes.ApprovalRequired, pending.ToolRiskSummary?.PolicyCode);
        Assert.NotNull(restored?.ToolRiskSummary);

        ApprovalResumeResult safeResume = await kernel.TryResumeApprovalAsync(
            agent,
            new AgentHostApprovalResumeInput(
                result.Session.SessionId,
                result.Thread.ThreadId,
                pending.ApprovalId,
                ApprovalDecisionKind.Rejected,
                Text: "not approved"));
        ApprovalResolution? safeResolution = await kernel.GetApprovalResolutionAsync(pending.ApprovalId);

        Assert.True(safeResume.IsResumed);
        Assert.True(safeResume.Preflight.CanResume);
        Assert.NotNull(safeResume.Result);
        Assert.Equal(ApprovalDecisionKind.Rejected, safeResolution?.Decision);
        Assert.NotNull(safeResume.Preflight.Request.UserMessage);
    }

    [Fact]
    public async Task PreflightResumeApprovalAsync_ReturnsIssuesForMismatchedOrResolvedApproval()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "need approval"),
                    new[]
                    {
                        new ToolCall("call-approval-mismatch", "approval-mismatch.tool", "{}")
                    })
            }))
            .AddCapabilityPack(CreatePack("approval-mismatch", riskLevel: ToolRiskLevel.High), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = CreateAgentForPack(
            "agent-approval-mismatch",
            "Approval Mismatch",
            "approval-mismatch");
        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-approval-mismatch",
                MultimodalMessageFactory.Text(MessageRole.User, "run risky tool")));
        Assert.NotNull(result.PendingApproval);
        ApprovalRequest pending = result.PendingApproval;

        ApprovalResumePreflightResult mismatch = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(
                agent,
                new ApprovalResumeRequest(
                    "other-session",
                    result.Thread.ThreadId,
                    pending.ApprovalId,
                    ApprovalDecisionKind.Approved)));
        ApprovalResumeResult safeMismatch = await kernel.TryResumeApprovalAsync(
            agent,
            new ApprovalResumeRequest(
                "other-session",
                result.Thread.ThreadId,
                pending.ApprovalId,
                ApprovalDecisionKind.Approved));
        ApprovalResolution? mismatchResolution = await kernel.GetApprovalResolutionAsync(pending.ApprovalId);
        ApprovalDecisionCommitResult decision = await kernel.ApprovalStore.TryRecordDecisionAsync(pending, new ApprovalResolution(
            pending.ApprovalId,
            ApprovalDecisionKind.Cancelled,
            DateTimeOffset.UtcNow));
        ApprovalResumePreflightResult resolved = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(
                agent,
                new ApprovalResumeRequest(
                    result.Session.SessionId,
                    result.Thread.ThreadId,
                    pending.ApprovalId,
                    ApprovalDecisionKind.Approved)));

        Assert.False(mismatch.CanResume);
        Assert.Contains(mismatch.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.SessionMismatch);
        Assert.False(safeMismatch.IsResumed);
        Assert.Null(safeMismatch.Result);
        Assert.Null(mismatchResolution);
        Assert.Contains(safeMismatch.Preflight.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.SessionMismatch);
        Assert.False(resolved.CanResume);
        Assert.NotNull(resolved.ExistingResolution);
        Assert.Equal(ApprovalDecisionCommitOutcome.Recorded, decision.Outcome);
        Assert.Contains(resolved.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.DecisionConflict);
    }

    [Fact]
    public async Task TryResumeApprovalStreamingAsync_PublishesOnlyWhenPreflightPasses()
    {
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "need approval"),
                    new[]
                    {
                        new ToolCall("call-approval-streaming", "approval-streaming.tool", "{}")
                    }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "continued after rejection"),
                    Array.Empty<ToolCall>())
            }))
            .AddCapabilityPack(CreatePack("approval-streaming", riskLevel: ToolRiskLevel.High), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = CreateAgentForPack(
            "agent-approval-streaming",
            "Approval Streaming",
            "approval-streaming");
        AgentRunResult result = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-approval-streaming",
                MultimodalMessageFactory.Text(MessageRole.User, "run risky tool")));
        Assert.NotNull(result.PendingApproval);
        ApprovalRequest pending = result.PendingApproval;
        InMemoryAgentStreamSink rejectedSink = new();

        ApprovalResumeResult rejected = await kernel.TryResumeApprovalStreamingAsync(
            agent,
            new ApprovalResumeRequest(
                "other-session",
                result.Thread.ThreadId,
                pending.ApprovalId,
                ApprovalDecisionKind.Rejected),
            rejectedSink);
        ApprovalResolution? rejectedResolution = await kernel.GetApprovalResolutionAsync(pending.ApprovalId);
        InMemoryAgentStreamSink acceptedSink = new();
        ApprovalResumeResult accepted = await kernel.TryResumeApprovalStreamingAsync(
            agent,
            new AgentHostApprovalResumeInput(
                result.Session.SessionId,
                result.Thread.ThreadId,
                pending.ApprovalId,
                ApprovalDecisionKind.Rejected,
                Text: "reject with stream"),
            acceptedSink);
        ApprovalResolution? acceptedResolution = await kernel.GetApprovalResolutionAsync(pending.ApprovalId);

        Assert.False(rejected.IsResumed);
        Assert.Null(rejected.Result);
        Assert.Null(rejectedResolution);
        Assert.Empty(rejectedSink.Events);
        Assert.Contains(rejected.Preflight.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.SessionMismatch);
        Assert.True(accepted.IsResumed);
        Assert.NotNull(accepted.Result);
        Assert.Equal(ApprovalDecisionKind.Rejected, acceptedResolution?.Decision);
        Assert.Contains(acceptedSink.Events, @event => @event.Kind == AgentStreamEventKind.RunStarted);
        Assert.Contains(acceptedSink.Events, @event => @event.Kind == AgentStreamEventKind.RunCompleted);
    }

    [Fact]
    public async Task PreflightResumeApprovalAsync_DistinguishesRecoverableUnclaimedClaimedAppliedAndLegacyStates()
    {
        const string packId = "approval-preflight-claim";
        AgentKernel kernel = await AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(new FakeModelClient(new[]
            {
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "need approval"),
                    new[] { new ToolCall("call-current", $"{packId}.tool", "{}") }),
                new ModelCompletionResponse(
                    MultimodalMessageFactory.Text(MessageRole.Assistant, "need legacy approval"),
                    new[] { new ToolCall("call-legacy", $"{packId}.tool", "{}") })
            }))
            .AddCapabilityPack(CreatePack(packId, riskLevel: ToolRiskLevel.High), new FakeToolExecutor())
            .BuildAsync();
        AgentProfile agent = CreateAgentForPack("agent-approval-preflight-claim", "Approval Claim", packId);
        AgentRunResult pending = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-approval-preflight-claim",
                MultimodalMessageFactory.Text(MessageRole.User, "run"),
                "thread-approval-preflight-claim"));
        ApprovalRequest approval = Assert.IsType<ApprovalRequest>(pending.PendingApproval);
        ApprovalResumeRequest resume = new(
            pending.Session.SessionId,
            pending.Thread.ThreadId,
            approval.ApprovalId,
            ApprovalDecisionKind.Approved);
        await kernel.ApprovalStore.TryRecordDecisionAsync(approval, new ApprovalResolution(
            approval.ApprovalId,
            ApprovalDecisionKind.Approved,
            DateTimeOffset.UtcNow,
            Metadata: new Dictionary<string, string>
            {
                [ApprovalMetadataKeys.ContinuationProtocol] = ApprovalContinuationProtocols.DecisionClaimV1
            }));

        ApprovalResumePreflightResult unclaimed = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, resume));
        Assert.True(unclaimed.CanResume);
        Assert.NotNull(unclaimed.ExistingResolution);
        Assert.Null(unclaimed.ExistingContinuation);

        ApprovalContinuationClaimResult claim = await kernel.ApprovalStore.TryClaimContinuationAsync(
            new ApprovalContinuationClaimRequest(
                approval.ApprovalId,
                "claim-preflight",
                approval.Session.SessionId,
                approval.Thread.ThreadId,
                approval.Thread.AgentId,
                approval.Checkpoint.CheckpointId,
                approval.Checkpoint.Metadata?[OrchestrationEventMetadataKeys.RunId],
                approval.ToolCall?.CallId,
                DateTimeOffset.UtcNow));
        Assert.Equal(ApprovalContinuationClaimOutcome.Claimed, claim.Outcome);
        ApprovalResumePreflightResult claimed = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, resume));
        Assert.False(claimed.CanResume);
        Assert.Contains(claimed.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.ContinuationAlreadyClaimed);

        Assert.Equal(
            ApprovalContinuationCompletionOutcome.Applied,
            await kernel.ApprovalStore.TryMarkContinuationAppliedAsync(
                claim.Continuation!.Identity,
                DateTimeOffset.UtcNow));
        ApprovalResumePreflightResult applied = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(agent, resume));
        Assert.False(applied.CanResume);
        Assert.Contains(applied.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.ContinuationAlreadyApplied);

        AgentRunResult legacyPending = await kernel.RunAsync(
            agent,
            new AgentRunRequest(
                "session-approval-preflight-legacy",
                MultimodalMessageFactory.Text(MessageRole.User, "run legacy"),
                "thread-approval-preflight-legacy"));
        ApprovalRequest legacyApproval = Assert.IsType<ApprovalRequest>(legacyPending.PendingApproval);
        await kernel.ApprovalStore.TryRecordDecisionAsync(legacyApproval, new ApprovalResolution(
            legacyApproval.ApprovalId,
            ApprovalDecisionKind.Approved,
            DateTimeOffset.UtcNow));
        ApprovalResumePreflightResult legacy = await kernel.PreflightResumeApprovalAsync(
            new ApprovalResumePreflightRequest(
                agent,
                new ApprovalResumeRequest(
                    legacyPending.Session.SessionId,
                    legacyPending.Thread.ThreadId,
                    legacyApproval.ApprovalId,
                    ApprovalDecisionKind.Approved)));
        Assert.False(legacy.CanResume);
        Assert.Contains(legacy.Issues, issue =>
            issue.Code == ApprovalResumePreflightIssueCodes.DecisionConflict);
    }

    [Fact]
    public async Task BuildAsync_ThrowsWhenRequiredAdapterIsMissing()
    {
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => AgentKernelBuilder.Create().BuildAsync());

        Assert.Contains("_conversationStore", exception.Message);
        Assert.Contains("WithRuntimeStore", exception.Message);
    }

    [Fact]
    public async Task MissingAdapters_ReportThePublicSetupMethods()
    {
        var builder = AgentKernelBuilder.Create()
            .WithConversationStore(new InMemoryConversationStore());
        await ExpectAsync("WithThreadStateStore");
        builder.WithThreadStateStore(new InMemoryThreadStateStore());
        await ExpectAsync("WithModelClient");
        builder.WithModelClient(new FakeModelClient(Array.Empty<ModelCompletionResponse>()));
        await ExpectAsync("WithToolExecutor");
        builder.WithToolExecutor(new FakeToolExecutor());
        await ExpectAsync("WithApprovalStore");

        async Task ExpectAsync(string setup)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
            Assert.Contains(setup, error.Message);
        }
    }

    [Theory]
    [InlineData(null, "echo", false, true)]
    [InlineData("echo", "echo_v2", true, true)]
    [InlineData("echo", "ECHO", false, false)]
    public async Task StaticRoutes_ExplainCatalogMismatchesWithoutGrantingTools(
        string? definition, string route, bool missingExecutor, bool missingDefinition)
    {
        var builder = AgentKernelBuilder.Create()
            .WithRuntimeStore(new InMemoryAgentRuntimeStore())
            .WithModelClient(new FakeModelClient(Array.Empty<ModelCompletionResponse>()))
            .AddToolExecutor(route, new FakeToolExecutor());
        if (definition is not null)
            builder.WithToolCatalog(new StaticToolCatalog([new ToolDefinition(definition, "Echo", "Echo", ToolRiskLevel.Low)]));
        await using var kernel = await builder.BuildAsync();
        Assert.Equal(missingExecutor, kernel.CapabilityPackDiagnostics.Any(d =>
            d.Code == "tool.executor.missing" && d.ToolId == definition));
        Assert.Equal(missingDefinition, kernel.CapabilityPackDiagnostics.Any(d =>
            d.Code == "tool.definition.missing" && d.ToolId == route));
        Assert.Equal(!missingDefinition, kernel.ToolCatalog.TryGetDefinition(route, out _));
    }

    private static CapabilityPackDefinition CreatePack(
        string packId,
        bool isEnabled = true,
        ToolRiskLevel riskLevel = ToolRiskLevel.Low)
    {
        return new CapabilityPackDefinition(
            packId,
            packId,
            "Test pack.",
            new[]
            {
                new CapabilityDefinition(
                    $"{packId}.capability",
                    $"{packId} capability",
                    "Test capability.",
                    riskLevel)
            },
            new[]
            {
                new ToolDefinition(
                    $"{packId}.tool",
                    $"{packId} tool",
                    "Test tool.",
                    riskLevel,
                    CapabilityId: $"{packId}.capability")
            },
            IsEnabled: isEnabled);
    }

    private static AgentProfile CreateAgentForPack(
        string agentId,
        string displayName,
        string packId)
    {
        return AgentProfile.CreateWithCapabilities(
            agentId,
            displayName,
            "Test agent.",
            new[]
            {
                new AgentCapabilityGrant($"{packId}.capability", CapabilityPermission.Execute)
            });
    }

    private static ModelCompletionRequest CreateModelPreflightRequest(
        AgentProfile agent,
        ToolDefinition tool)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MultimodalMessage imageMessage = new(
            "message-model-preflight",
            MessageRole.User,
            new MessagePart[]
            {
                new TextMessagePart("describe this image"),
                new ImageMessagePart("image/png", new byte[] { 1, 2, 3 }, "screen.png")
            },
            now);
        SessionDescriptor session = new("session-model-preflight", agent.AgentId, now);
        ConversationThread thread = new(
            "thread-model-preflight",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            now,
            now);
        MemoryContextEnvelope memory = new(
            new[] { imageMessage },
            Array.Empty<RetrievedMemoryItem>(),
            new[] { imageMessage });

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            null,
            new[] { imageMessage },
            memory,
            Array.Empty<SkillDefinition>(),
            new[] { tool },
            Iteration: 0,
            ModelResponseFormat.JsonObject());
    }

    private static CapabilityPackDefinition CreateRiskPack()
    {
        return new CapabilityPackDefinition(
            "risk",
            "Risk pack",
            "Test risk pack.",
            new[]
            {
                new CapabilityDefinition(
                    "risk.capability",
                    "Risk capability",
                    "Test capability.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "risk.tool",
                    "Risk tool",
                    "Test risky tool.",
                    ToolRiskLevel.High,
                    RequiresConfirmation: true,
                    CapabilityId: "risk.capability",
                    RequiredPermission: CapabilityPermission.Modify,
                    DefaultTimeoutSeconds: 30,
                    SupportsCancellation: false,
                    SideEffectKind: ToolSideEffectKind.Modify,
                    IsDestructive: true,
                    RequiredScopes: new[]
                    {
                        new CapabilityScope("path", "C:\\temp", CapabilityScopeMatchKind.Prefix)
                    })
            });
    }

    private static CapabilityPackDefinition CreatePreflightPack()
    {
        const string schema = """
            {
              "type": "object",
              "required": [ "path" ],
              "properties": {
                "path": { "type": "string", "minLength": 1 }
              },
              "additionalProperties": false
            }
            """;

        return new CapabilityPackDefinition(
            "preflight",
            "Preflight pack",
            "Test preflight pack.",
            new[]
            {
                new CapabilityDefinition(
                    "preflight.capability",
                    "Preflight capability",
                    "Test capability.",
                    ToolRiskLevel.Low)
            },
            new[]
            {
                new ToolDefinition(
                    "preflight.tool",
                    "Preflight tool",
                    "Test preflight tool.",
                    ToolRiskLevel.Low,
                    ParametersJsonSchema: schema,
                    CapabilityId: "preflight.capability",
                    RequiredPermission: CapabilityPermission.Read,
                    SideEffectKind: ToolSideEffectKind.Read)
            });
    }

    private static CapabilityPackDefinition CreateProfileValidationPack()
    {
        return new CapabilityPackDefinition(
            "profile",
            "Profile pack",
            "Test profile validation pack.",
            new[]
            {
                new CapabilityDefinition(
                    "profile.capability",
                    "Profile capability",
                    "Test capability.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "profile.modify",
                    "Profile modify",
                    "Requires modify permission.",
                    ToolRiskLevel.High,
                    CapabilityId: "profile.capability",
                    RequiredPermission: CapabilityPermission.Modify,
                    SideEffectKind: ToolSideEffectKind.Modify)
            });
    }

    private static CapabilityPackDefinition CreateToolAccessPack()
    {
        return new CapabilityPackDefinition(
            "access",
            "Access pack",
            "Test access report pack.",
            new[]
            {
                new CapabilityDefinition(
                    "access.capability",
                    "Access capability",
                    "Test capability.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "access.read",
                    "Access read",
                    "Read-only tool.",
                    ToolRiskLevel.Low,
                    CapabilityId: "access.capability",
                    RequiredPermission: CapabilityPermission.Read,
                    SideEffectKind: ToolSideEffectKind.Read),
                new ToolDefinition(
                    "access.modify",
                    "Access modify",
                    "Modify tool.",
                    ToolRiskLevel.High,
                    CapabilityId: "access.capability",
                    RequiredPermission: CapabilityPermission.Modify,
                    SideEffectKind: ToolSideEffectKind.Modify)
            });
    }

    private static CapabilityPackDefinition CreateCapabilityAccessPack()
    {
        return new CapabilityPackDefinition(
            "capability-access",
            "Capability access pack",
            "Test capability access report pack.",
            new[]
            {
                new CapabilityDefinition(
                    "capability-access.alpha",
                    "Capability access alpha",
                    "Alpha capability.",
                    ToolRiskLevel.Low),
                new CapabilityDefinition(
                    "capability-access.beta",
                    "Capability access beta",
                    "Beta capability.",
                    ToolRiskLevel.High)
            },
            new[]
            {
                new ToolDefinition(
                    "capability-access.alpha.read",
                    "Alpha read",
                    "Read alpha.",
                    ToolRiskLevel.Low,
                    CapabilityId: "capability-access.alpha",
                    RequiredPermission: CapabilityPermission.Read)
            });
    }

    private sealed class FakeModelClient : IModelClient
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public FakeModelClient(IEnumerable<ModelCompletionResponse> responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class HealthModelClient : IModelClient, IModelClientCapabilityProvider
    {
        public ModelClientCapabilities Capabilities { get; } = new(
            "health-provider",
            "health-model",
            SupportsStreaming: true,
            SupportsToolCalling: true,
            SupportsVision: true,
            SupportsStructuredOutput: true,
            ToolCallFormat: ModelToolCallFormat.OpenAiChatTools,
            VisionInputFormat: ModelVisionInputFormat.OpenAiImageUrl,
            StructuredOutputFormat: ModelStructuredOutputFormat.OpenAiResponseFormat);

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "healthy"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class LimitedModelClient : IModelClient, IModelClientCapabilityProvider
    {
        public ModelClientCapabilities Capabilities { get; } = new(
            "limited-provider",
            "limited-model");

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "limited"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class CountingLimitedModelClient : IModelClient, IModelClientCapabilityProvider
    {
        public int CallCount { get; private set; }

        public ModelClientCapabilities Capabilities { get; } = new(
            "counting-limited-provider",
            "counting-limited-model");

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "should not be called"),
                Array.Empty<ToolCall>()));
        }
    }

    private sealed class FakeToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                "ok"));
        }
    }

    private sealed class CapturingToolExecutor : IToolExecutor
    {
        private readonly string _output;

        public CapturingToolExecutor(string output)
        {
            _output = output;
        }

        public int CallCount { get; private set; }

        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ToolResult(
                toolCall.CallId,
                toolCall.ToolId,
                true,
                _output));
        }
    }

    private sealed class CountingMiddleware : IToolExecutionMiddleware
    {
        public int InvokeCount { get; private set; }

        public async Task<ToolResult> InvokeAsync(
            ToolExecutionPipelineContext context,
            ToolExecutionDelegate next,
            CancellationToken cancellationToken = default)
        {
            InvokeCount++;
            return await next(context, cancellationToken);
        }
    }

    private sealed class CountingToolRiskExplainer : IToolRiskExplainer
    {
        public int CallCount { get; private set; }

        public string? LastToolId { get; private set; }

        public ToolRiskSummary Explain(
            ToolRiskExplainRequest request,
            ToolDefinition definition,
            ToolPolicyDecision? policyDecision = null)
        {
            CallCount++;
            LastToolId = definition.ToolId;
            return DefaultToolRiskExplainer.Instance.Explain(request, definition, policyDecision);
        }
    }

    private sealed class StaticSkillRegistry : ISkillRegistry
    {
        private readonly IReadOnlyList<SkillDefinition> _skills;

        public StaticSkillRegistry(IReadOnlyList<SkillDefinition> skills)
        {
            _skills = skills;
        }

        public Task<IReadOnlyList<SkillDefinition>> GetSkillsAsync(
            AgentProfile agent,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (agent.EnabledSkillIds is null || agent.EnabledSkillIds.Count == 0)
            {
                return Task.FromResult(_skills);
            }

            IReadOnlyList<SkillDefinition> filtered = _skills
                .Where(skill => agent.EnabledSkillIds.Contains(skill.SkillId, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult(filtered);
        }
    }

    private sealed class RejectingToolArgumentValidator : IToolArgumentValidator
    {
        public int CallCount { get; private set; }

        public ToolArgumentValidationResult Validate(
            ToolDefinition definition,
            ToolCall call)
        {
            CallCount++;
            return ToolArgumentValidationResult.Invalid(
                "custom validator rejected arguments",
                "tool.validation.custom");
        }
    }

    private static ToolExecutionContext CreateExecutionContext()
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-router-test", "Router Test", "Test agent.");
        SessionDescriptor session = new("session-router-test", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-router-test",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        return new ToolExecutionContext(session, thread, agent);
    }
}
