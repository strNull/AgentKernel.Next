using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    public Task<AgentRunSnapshot> GetSnapshotAsync(
        AgentRunSnapshotRequest request,
        CancellationToken cancellationToken = default)
    {
        return SnapshotReader.GetSnapshotAsync(request, cancellationToken);
    }

    public Task<AgentRunTimeline> GetTimelineAsync(
        AgentRunTimelineRequest request,
        CancellationToken cancellationToken = default)
    {
        return TimelineReader.GetTimelineAsync(request, cancellationToken);
    }

    public Task<IReadOnlyList<AgentRunSummary>> QueryRunSummariesAsync(
        AgentRunSummaryQuery query,
        CancellationToken cancellationToken = default)
    {
        return SummaryReader.QueryAsync(query, cancellationToken);
    }

    public Task<IReadOnlyList<SessionDescriptor>> QuerySessionsAsync(
        SessionQuery query,
        CancellationToken cancellationToken = default)
    {
        return ConversationStore.QuerySessionsAsync(query, cancellationToken);
    }

    public Task<SessionDescriptor?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        return ConversationStore.GetSessionAsync(sessionId, cancellationToken);
    }

    public Task<ConversationThread?> GetThreadAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return ThreadStateStore.GetAsync(threadId, cancellationToken);
    }

    public Task<IReadOnlyList<ConversationThread>> QueryThreadsAsync(
        ConversationThreadQuery query,
        CancellationToken cancellationToken = default)
    {
        return ThreadStateStore.QueryAsync(query, cancellationToken);
    }

    public Task<IReadOnlyList<MultimodalMessage>> GetThreadMessagesAsync(
        string threadId,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        return ConversationStore.GetMessagesAsync(threadId, take, cancellationToken);
    }

    public Task<WorkflowCheckpoint?> GetCheckpointAsync(
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        return ThreadStateStore.GetCheckpointAsync(checkpointId, cancellationToken);
    }

    public Task<WorkflowCheckpoint?> GetLatestCheckpointAsync(
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return ThreadStateStore.GetLatestCheckpointAsync(threadId, cancellationToken);
    }

    public Task<AgentPlan?> GetPlanAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        return PlanStore is null
            ? Task.FromResult<AgentPlan?>(null)
            : PlanStore.GetPlanAsync(planId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentPlan>> QueryPlansAsync(
        AgentPlanQuery query,
        CancellationToken cancellationToken = default)
    {
        return PlanStore is null
            ? Task.FromResult<IReadOnlyList<AgentPlan>>(Array.Empty<AgentPlan>())
            : PlanStore.QueryPlansAsync(query, cancellationToken);
    }

    public Task<PlanCheckpoint?> GetLatestPlanCheckpointAsync(
        string planId,
        CancellationToken cancellationToken = default)
    {
        return PlanStore is null
            ? Task.FromResult<PlanCheckpoint?>(null)
            : PlanStore.GetLatestPlanCheckpointAsync(planId, cancellationToken);
    }

    public async Task<AgentProfileValidationResult> ValidateAgentProfileAsync(
        AgentProfileValidationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return await AgentProfileValidator.ValidateAsync(
            request,
            ToolCatalog,
            CapabilityRegistry,
            SkillRegistry,
            PolicyEvaluator,
            cancellationToken);
    }

    public async Task<AgentConfigurationReport> GetAgentConfigurationReportAsync(
        AgentConfigurationReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        cancellationToken.ThrowIfCancellationRequested();

        AgentProfileValidationResult validation = await ValidateAgentProfileAsync(
            new AgentProfileValidationRequest(request.Agent, request.Metadata),
            cancellationToken);
        AgentCapabilityAccessReport capabilityAccess = await GetCapabilityAccessReportAsync(
            new AgentCapabilityAccessReportRequest(
                request.Agent,
                request.IncludeUngrantedCapabilities,
                request.Metadata),
            cancellationToken);
        AgentToolAccessReport toolAccess = await GetToolAccessReportAsync(
            new AgentToolAccessReportRequest(
                request.Agent,
                request.IncludeDeniedTools,
                request.IncludeRiskSummaries,
                request.Metadata),
            cancellationToken);
        AgentSkillAccessReport skillAccess = await GetSkillAccessReportAsync(
            new AgentSkillAccessReportRequest(
                request.Agent,
                IncludeDisabled: true,
                request.Metadata),
            cancellationToken);
        IReadOnlyList<SkillDefinition> skills = await GetAvailableSkillsAsync(
            request.Agent,
            cancellationToken);

        return new AgentConfigurationReport(
            request.Agent,
            validation,
            capabilityAccess,
            toolAccess,
            skills,
            request.Metadata,
            skillAccess);
    }

    public Task<IReadOnlyList<CapabilityPackDefinition>> GetCapabilityPacksAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CapabilityPacks);
    }

    public Task<CapabilityPackDefinition?> GetCapabilityPackAsync(
        string packId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            throw new ArgumentException("Capability pack id is required.", nameof(packId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        CapabilityPackDefinition? pack = CapabilityPacks.FirstOrDefault(candidate =>
            candidate.PackId.Equals(packId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(pack);
    }

    public Task<CapabilityPackHealth?> GetCapabilityPackHealthAsync(
        string packId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            throw new ArgumentException("Capability pack id is required.", nameof(packId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        CapabilityPackHealth? health = CapabilityPackHealth.FirstOrDefault(candidate =>
            candidate.PackId.Equals(packId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(health);
    }

    public Task<IReadOnlyList<CapabilityPackReport>> GetCapabilityPackReportsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<CapabilityPackReport> reports = CapabilityPackHealth
            .Select(CreateCapabilityPackReport)
            .ToArray();
        return Task.FromResult(reports);
    }

    public Task<CapabilityPackReport?> GetCapabilityPackReportAsync(
        string packId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packId))
        {
            throw new ArgumentException("Capability pack id is required.", nameof(packId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        CapabilityPackHealth? health = CapabilityPackHealth.FirstOrDefault(candidate =>
            candidate.PackId.Equals(packId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(health is null ? null : CreateCapabilityPackReport(health));
    }

    private CapabilityPackReport CreateCapabilityPackReport(CapabilityPackHealth health)
    {
        CapabilityPackDefinition? definition = CapabilityPacks.FirstOrDefault(pack =>
            pack.PackId.Equals(health.PackId, StringComparison.OrdinalIgnoreCase));

        return new CapabilityPackReport(
            health.PackId,
            definition,
            health,
            definition is not null,
            definition?.Capabilities ?? Array.Empty<CapabilityDefinition>(),
            definition?.Tools ?? Array.Empty<ToolDefinition>(),
            health.Diagnostics);
    }

    public Task<MemoryIngestionResult> IngestMemoryAsync(
        MemoryIngestionRequest request,
        CancellationToken cancellationToken = default)
    {
        return RequireMemoryIngestionPipeline().IngestAsync(request, cancellationToken);
    }

    public Task<MemoryDocument?> GetMemoryDocumentAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        return RequireVectorMemoryStore().GetAsync(collection, documentId, cancellationToken);
    }

    public Task<IReadOnlyList<MemoryDocument>> QueryMemoryDocumentsAsync(
        MemoryDocumentQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireVectorMemoryStore().QueryAsync(query, cancellationToken);
    }

    public Task<bool> DeleteMemoryDocumentAsync(
        string collection,
        string documentId,
        CancellationToken cancellationToken = default)
    {
        return DeleteMemoryDocumentAsync(
            new MemoryDocumentDeleteRequest(collection, documentId),
            cancellationToken);
    }

    public async Task<bool> DeleteMemoryDocumentAsync(
        MemoryDocumentDeleteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        MemoryAccessPolicyRequest policyRequest = new(
            MemoryAccessKind.Delete,
            request.Collection,
            CapabilityPermission.Modify,
            request.Agent,
            request.SessionId,
            request.ThreadId,
            Metadata: CreateMemoryDocumentDeleteMetadata(request));
        MemoryAccessPolicyDecision policyDecision = MemoryAccessPolicy.Evaluate(policyRequest);
        if (!policyDecision.IsAllowed)
        {
            await RecordMemoryAccessAsync(
                policyRequest,
                policyDecision,
                documentCount: 1,
                resultCount: 0,
                cancellationToken);
            return false;
        }

        bool deleted = await RequireVectorMemoryStore().DeleteAsync(
            request.Collection,
            request.DocumentId,
            cancellationToken);
        await RecordMemoryAccessAsync(
            policyRequest,
            policyDecision,
            documentCount: 1,
            resultCount: deleted ? 1 : 0,
            cancellationToken);

        return deleted;
    }

    public Task<IReadOnlyList<MemoryAccessRecord>> QueryMemoryAccessAsync(
        MemoryAccessAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireMemoryAccessAuditStore().QueryAsync(query, cancellationToken);
    }

    public Task<MemoryAccessRecord?> GetMemoryAccessAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        return RequireMemoryAccessAuditStore().GetAsync(recordId, cancellationToken);
    }

    public Task<IReadOnlyList<ToolExecutionRecord>> QueryToolExecutionsAsync(
        ToolExecutionAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireToolExecutionAuditStore().QueryAsync(query, cancellationToken);
    }

    public Task<ToolExecutionRecord?> GetToolExecutionAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        return RequireToolExecutionAuditStore().GetAsync(recordId, cancellationToken);
    }

    public Task<IReadOnlyList<CapabilityDefinition>> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CapabilityRegistry.GetCapabilities());
    }

    public Task<AgentCapabilityAccessReport> GetCapabilityAccessReportAsync(
        AgentCapabilityAccessReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        cancellationToken.ThrowIfCancellationRequested();

        List<AgentCapabilityAccessReportItem> items = new();
        foreach (CapabilityDefinition capability in CapabilityRegistry.GetCapabilities())
        {
            AgentCapabilityGrant[] grants = request.Agent.CapabilityGrants?
                .Where(grant => grant.CapabilityId.Equals(capability.CapabilityId, StringComparison.OrdinalIgnoreCase))
                .ToArray()
                ?? Array.Empty<AgentCapabilityGrant>();
            bool isGranted = grants.Length > 0;
            if (!request.IncludeUngranted && !isGranted)
            {
                continue;
            }

            CapabilityPermission effectivePermission = isGranted
                ? grants.Max(grant => grant.Permission)
                : CapabilityPermission.None;
            bool requiresApproval = grants.Any(grant => grant.RequiresApproval);
            CapabilityScope[] scopes = grants
                .SelectMany(grant => grant.Scopes ?? Array.Empty<CapabilityScope>())
                .ToArray();

            items.Add(new AgentCapabilityAccessReportItem(
                capability,
                grants,
                isGranted,
                effectivePermission,
                requiresApproval,
                scopes));
        }

        return Task.FromResult(new AgentCapabilityAccessReport(
            request.Agent,
            items,
            request.Metadata));
    }

    public Task<CapabilityDefinition?> GetCapabilityDefinitionAsync(
        string capabilityId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(capabilityId))
        {
            throw new ArgumentException("Capability id is required.", nameof(capabilityId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        CapabilityRegistry.TryGetDefinition(capabilityId, out CapabilityDefinition? definition);
        return Task.FromResult(definition);
    }

    public Task<ToolDefinition?> GetToolDefinitionAsync(
        string toolId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            throw new ArgumentException("Tool id is required.", nameof(toolId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        ToolCatalog.TryGetDefinition(toolId, out ToolDefinition? definition);
        return Task.FromResult(definition);
    }

    public Task<IReadOnlyList<ToolDefinition>> GetAvailableToolsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<ToolDefinition> tools = ToolCatalog.GetAvailableTools(agent)
            .Where(definition => PolicyEvaluator.EvaluateToolUse(
                new ToolPolicyEvaluationRequest(agent, definition)).IsAllowed)
            .ToArray();
        return Task.FromResult(tools);
    }

    public Task<AgentToolAccessReport> GetToolAccessReportAsync(
        AgentToolAccessReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        cancellationToken.ThrowIfCancellationRequested();

        List<AgentToolAccessReportItem> items = new();
        foreach (ToolDefinition definition in ToolCatalog.GetAvailableTools(request.Agent))
        {
            ToolPolicyDecision decision = PolicyEvaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(
                request.Agent,
                definition,
                Metadata: request.Metadata));
            if (!request.IncludeDenied && !decision.IsAllowed)
            {
                continue;
            }

            ToolRiskSummary? riskSummary = null;
            if (request.IncludeRiskSummaries)
            {
                riskSummary = ToolRiskExplainer.Explain(
                    new ToolRiskExplainRequest(
                        definition.ToolId,
                        request.Agent,
                        Metadata: request.Metadata),
                    definition,
                    decision);
            }

            items.Add(new AgentToolAccessReportItem(definition, decision, riskSummary));
        }

        return Task.FromResult(new AgentToolAccessReport(
            request.Agent,
            items,
            request.Metadata));
    }

    public Task<ToolUsePreflightResult> PreflightToolUseAsync(
        ToolUsePreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(request.ToolCall);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ToolCatalog.TryGetDefinition(request.ToolCall.ToolId, out ToolDefinition? definition) ||
            definition is null)
        {
            ToolPolicyDecision policyDecision = ToolPolicyDecision.Deny(
                $"Tool '{request.ToolCall.ToolId}' was not found in the configured tool catalog.",
                ToolPolicyDecisionCodes.ToolNotFound);
            ToolArgumentValidationResult argumentValidation = ToolArgumentValidationResult.Invalid(
                $"Tool '{request.ToolCall.ToolId}' was not found.",
                ToolExecutionResultCodes.NotFound);
            return Task.FromResult(new ToolUsePreflightResult(
                request.ToolCall,
                null,
                policyDecision,
                argumentValidation));
        }

        ToolPolicyDecision decision = PolicyEvaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(
            request.Agent,
            definition,
            request.ToolCall,
            request.Session,
            request.Thread,
            request.Metadata));
        ToolArgumentValidationResult validation = ToolArgumentValidator.Validate(definition, request.ToolCall);
        ToolRiskSummary riskSummary = ToolRiskExplainer.Explain(
            new ToolRiskExplainRequest(
                definition.ToolId,
                request.Agent,
                request.ToolCall,
                request.Session,
                request.Thread,
                request.Metadata),
            definition,
            decision);

        return Task.FromResult(new ToolUsePreflightResult(
            request.ToolCall,
            definition,
            decision,
            validation,
            riskSummary));
    }

    public Task<ModelRequestPreflightResult> PreflightModelRequestAsync(
        ModelRequestPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ModelRequestPreflightEvaluator.Evaluate(ModelCapabilities, request));
    }

    public async Task<AgentRunPreflightResult> PreflightRunAsync(
        AgentRunPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(request.Request);
        ArgumentNullException.ThrowIfNull(request.Request.UserMessage);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentProfile agent = request.Agent;
        AgentRunRequest runRequest = request.Request;
        SessionDescriptor session = new(
            runRequest.SessionId,
            agent.AgentId,
            now,
            runRequest.Metadata);
        ConversationThread thread = new(
            string.IsNullOrWhiteSpace(runRequest.ThreadId)
                ? $"preflight-{Guid.NewGuid():N}"
                : runRequest.ThreadId,
            runRequest.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            now,
            now,
            Metadata: runRequest.Metadata);

        AgentProfileValidationResult validation = await ValidateAgentProfileAsync(
            new AgentProfileValidationRequest(agent, request.Metadata),
            cancellationToken);
        AgentToolAccessReport toolAccess = await GetToolAccessReportAsync(
            new AgentToolAccessReportRequest(
                agent,
                request.IncludeDeniedTools,
                request.IncludeRiskSummaries,
                request.Metadata),
            cancellationToken);
        IReadOnlyList<SkillDefinition> skills = await GetAvailableSkillsAsync(agent, cancellationToken);
        IReadOnlyList<ToolDefinition> allowedTools = ToolCatalog
            .GetAvailableTools(agent)
            .Where(tool => PolicyEvaluator.EvaluateToolUse(
                new ToolPolicyEvaluationRequest(
                    agent,
                    tool,
                    Session: session,
                    Thread: thread,
                    Metadata: request.Metadata)).IsAllowed)
            .ToArray();
        IReadOnlyList<ToolDefinition> modelVisibleTools = ModelRequestPreflightEvaluator
            .GetModelVisibleTools(ModelCapabilities, allowedTools);
        MemoryContextEnvelope memory = new(
            new[] { runRequest.UserMessage },
            Array.Empty<RetrievedMemoryItem>(),
            new[] { runRequest.UserMessage });
        ModelCompletionRequest modelRequest = new(
            session,
            thread,
            agent,
            Checkpoint: null,
            memory.ModelMessages,
            memory,
            skills,
            modelVisibleTools,
            Iteration: 0,
            runRequest.Options?.ResponseFormat);
        ModelRequestPreflightResult modelPreflight = ModelRequestPreflightEvaluator.Evaluate(
            ModelCapabilities,
            new ModelRequestPreflightRequest(
                modelRequest,
                request.RequireStreaming,
                request.Metadata));

        return new AgentRunPreflightResult(
            agent,
            runRequest,
            validation,
            toolAccess,
            skills,
            modelVisibleTools,
            modelPreflight,
            request.Metadata);
    }

    public Task<AgentRunPreflightResult> PreflightRunAsync(
        AgentHostRunPreflightRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        ArgumentNullException.ThrowIfNull(request.Input);

        return PreflightRunAsync(
            new AgentRunPreflightRequest(
                request.Agent,
                HostAdapter.ToRunRequest(request.Input),
                request.RequireStreaming,
                request.IncludeDeniedTools,
                request.IncludeRiskSummaries,
                request.Metadata),
            cancellationToken);
    }

    public Task<IReadOnlyList<SkillDefinition>> GetAvailableSkillsAsync(
        AgentProfile agent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return SkillRegistry.GetSkillsAsync(agent, cancellationToken);
    }

    public async Task<AgentSkillAccessReport> GetSkillAccessReportAsync(
        AgentSkillAccessReportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Agent);
        cancellationToken.ThrowIfCancellationRequested();

        AgentProfile allSkillsAgent = request.Agent with { EnabledSkillIds = null };
        IReadOnlyList<SkillDefinition> allSkills = await SkillRegistry.GetSkillsAsync(
            allSkillsAgent,
            cancellationToken);
        bool hasExplicitAllowlist =
            request.Agent.EnabledSkillIds is { Count: > 0 };
        HashSet<string> enabledSkillIds = request.Agent.EnabledSkillIds?
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AgentSkillAccessReportItem[] items = allSkills
            .Select(skill =>
            {
                bool matchedExplicitAllowlist =
                    hasExplicitAllowlist && enabledSkillIds.Contains(skill.SkillId);
                bool isEnabled =
                    !hasExplicitAllowlist || matchedExplicitAllowlist;
                return new AgentSkillAccessReportItem(
                    skill,
                    isEnabled,
                    matchedExplicitAllowlist);
            })
            .Where(item => request.IncludeDisabled || item.IsEnabled)
            .ToArray();

        return new AgentSkillAccessReport(
            request.Agent,
            items,
            request.Metadata);
    }

    public async Task<SkillDefinition?> GetSkillDefinitionAsync(
        string skillId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(skillId))
        {
            throw new ArgumentException("Skill id is required.", nameof(skillId));
        }

        AgentProfile lookupAgent = AgentProfile.CreateBasic(
            "__kernel_skill_lookup__",
            "Kernel Skill Lookup",
            "Internal skill lookup agent.",
            enabledSkillIds: new[] { skillId });
        IReadOnlyList<SkillDefinition> skills = await SkillRegistry.GetSkillsAsync(
            lookupAgent,
            cancellationToken);
        return skills.FirstOrDefault(skill =>
            skill.SkillId.Equals(skillId, StringComparison.OrdinalIgnoreCase));
    }

    public Task<ToolRiskSummary?> ExplainToolRiskAsync(
        ToolRiskExplainRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ToolCatalog.TryGetDefinition(request.ToolId, out ToolDefinition? definition) ||
            definition is null)
        {
            return Task.FromResult<ToolRiskSummary?>(null);
        }

        ToolPolicyDecision? policyDecision = request.Agent is null
            ? null
            : PolicyEvaluator.EvaluateToolUse(new ToolPolicyEvaluationRequest(
                request.Agent,
                definition,
                request.ToolCall,
                request.Session,
                request.Thread,
                request.Metadata));

        ToolRiskSummary summary = ToolRiskExplainer.Explain(request, definition, policyDecision);
        return Task.FromResult<ToolRiskSummary?>(summary);
    }

    public Task<IReadOnlyList<ModelInvocationRecord>> QueryModelInvocationsAsync(
        ModelInvocationAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireModelInvocationAuditStore().QueryAsync(query, cancellationToken);
    }

    public Task<ModelInvocationRecord?> GetModelInvocationAsync(
        string recordId,
        CancellationToken cancellationToken = default)
    {
        return RequireModelInvocationAuditStore().GetAsync(recordId, cancellationToken);
    }

    public Task<AgentArtifact> SaveArtifactAsync(
        AgentArtifactWriteRequest request,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        return RequireArtifactStore().SaveAsync(request, content, cancellationToken);
    }

    public Task<AgentArtifact?> GetArtifactAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        return RequireArtifactStore().GetAsync(artifactId, cancellationToken);
    }

    public Task<Stream> OpenArtifactReadAsync(
        string artifactId,
        CancellationToken cancellationToken = default)
    {
        return RequireArtifactStore().OpenReadAsync(artifactId, cancellationToken);
    }

    public Task<IReadOnlyList<AgentArtifact>> QueryArtifactsAsync(
        AgentArtifactQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireArtifactStore().QueryAsync(query, cancellationToken);
    }

    public Task<IReadOnlyList<OrchestrationEvent>> QueryOrchestrationEventsAsync(
        OrchestrationEventQuery query,
        CancellationToken cancellationToken = default)
    {
        return RequireOrchestrationEventStore().QueryAsync(query, cancellationToken);
    }

    public Task<OrchestrationEvent?> GetOrchestrationEventAsync(
        string eventId,
        CancellationToken cancellationToken = default)
    {
        return RequireOrchestrationEventStore().GetAsync(eventId, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentKernelErrorOccurrence>> QueryErrorsAsync(
        AgentKernelErrorQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        int take = NormalizeErrorTake(query.Take);
        if (take == 0)
        {
            return Array.Empty<AgentKernelErrorOccurrence>();
        }

        List<AgentKernelErrorOccurrence> errors = new();
        if (OrchestrationEventStore is not null)
        {
            IReadOnlyList<OrchestrationEvent> events = await OrchestrationEventStore.QueryAsync(
                new OrchestrationEventQuery(
                    query.SessionId,
                    query.ThreadId,
                    EventType: null,
                    query.FromUtc,
                    query.ToUtc,
                    take),
                cancellationToken);
            errors.AddRange(events.SelectMany(ToErrorOccurrence));
        }

        if (ToolExecutionAuditStore is not null)
        {
            IReadOnlyList<ToolExecutionRecord> toolRecords = await ToolExecutionAuditStore.QueryAsync(
                new ToolExecutionAuditQuery(
                    query.SessionId,
                    query.ThreadId,
                    query.AgentId,
                    Take: take,
                    FromUtc: query.FromUtc,
                    ToUtc: query.ToUtc),
                cancellationToken);
            errors.AddRange(toolRecords.SelectMany(ToErrorOccurrence));
        }

        if (ModelInvocationAuditStore is not null)
        {
            IReadOnlyList<ModelInvocationRecord> modelRecords = await ModelInvocationAuditStore.QueryAsync(
                new ModelInvocationAuditQuery(
                    query.SessionId,
                    query.ThreadId,
                    query.AgentId,
                    FromUtc: query.FromUtc,
                    ToUtc: query.ToUtc,
                    Take: take),
                cancellationToken);
            errors.AddRange(modelRecords.SelectMany(ToErrorOccurrence));
        }

        return errors
            .Where(error => MatchesErrorQuery(error, query))
            .OrderByDescending(error => error.OccurredAtUtc)
            .Take(take)
            .ToArray();
    }

}
