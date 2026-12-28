namespace AgentKernel.Next.Abstractions;

/// <summary>
/// 面向 Host 的工作流诊断快照查询条件。
/// </summary>
public sealed record AgentRunSnapshotRequest(
    string ThreadId,
    int RecentMessageCount = 20,
    int RecentEventCount = 50,
    int RecentToolExecutionCount = 50,
    int RecentArtifactCount = 50,
    int RecentModelInvocationCount = 50,
    int RecentErrorCount = 50);

/// <summary>
/// 面向仪表盘、日志、调试器和 Host UI 面板的工作流聚合状态。
/// </summary>
public sealed record AgentRunSnapshot(
    ConversationThread? Thread,
    WorkflowCheckpoint? LatestCheckpoint,
    AgentRunControlSignal? PendingControlSignal,
    IReadOnlyList<MultimodalMessage> RecentMessages,
    IReadOnlyList<OrchestrationEvent> RecentEvents,
    IReadOnlyList<ToolExecutionRecord> RecentToolExecutions,
    IReadOnlyList<AgentArtifact> RecentArtifacts,
    IReadOnlyList<ModelInvocationRecord> RecentModelInvocations,
    IReadOnlyList<AgentKernelErrorOccurrence> RecentErrors,
    AgentPlan? LatestPlan = null,
    PlanCheckpoint? LatestPlanCheckpoint = null);

/// <summary>
/// 已组合 Kernel 实例的整体健康状态。
/// </summary>
public enum AgentKernelHealthStatus
{
    Healthy = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// 单个 Kernel 组件的健康状态。
/// </summary>
public enum AgentKernelComponentHealthStatus
{
    Healthy = 0,
    Warning = 1,
    Error = 2,
    Disabled = 3
}

/// <summary>
/// 面向 Host 的单个 Kernel 组件或可选扩展健康状态。
/// </summary>
public sealed record AgentKernelHealthComponent(
    string ComponentId,
    string DisplayName,
    AgentKernelComponentHealthStatus Status,
    bool Required,
    string? Message = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Stable component identifiers used by kernel health and descriptor surfaces.
/// </summary>
public static class AgentKernelComponentIds
{
    public const string Orchestrator = "orchestrator";
    public const string Runtime = "runtime";
    public const string ConversationStore = "conversation-store";
    public const string ThreadStateStore = "thread-state-store";
    public const string ApprovalStore = "approval-store";
    public const string RunControlStore = "run-control-store";
    public const string ToolCatalog = "tool-catalog";
    public const string CapabilityRegistry = "capability-registry";
    public const string PolicyEvaluator = "policy-evaluator";
    public const string HostAdapter = "host-adapter";
    public const string SummaryReader = "summary-reader";
    public const string SnapshotReader = "snapshot-reader";
    public const string TimelineReader = "timeline-reader";
    public const string ToolExecutionAuditStore = "tool-execution-audit-store";
    public const string ModelInvocationAuditStore = "model-invocation-audit-store";
    public const string OrchestrationEventStore = "orchestration-event-store";
    public const string ArtifactStore = "artifact-store";
    public const string VectorMemoryStore = "vector-memory-store";
    public const string MemoryIngestionPipeline = "memory-ingestion-pipeline";
    public const string MemoryAccessAuditStore = "memory-access-audit-store";
    public const string JobRunner = "job-runner";
    public const string JobScheduler = "job-scheduler";
}

/// <summary>
/// 面向 Host 的 Kernel 组合健康摘要。
/// </summary>
public sealed record AgentKernelHealth(
    AgentKernelHealthStatus Status,
    DateTimeOffset CheckedAtUtc,
    ModelClientCapabilities ModelCapabilities,
    IReadOnlyList<AgentKernelHealthComponent> Components,
    IReadOnlyList<CapabilityPackHealth> CapabilityPacks,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Metadata keys used by kernel health and descriptor surfaces.
/// </summary>
public static class AgentKernelDiagnosticsMetadataKeys
{
    public const string LoadedToolCount = "loadedToolCount";
    public const string CapabilityCount = "capabilityCount";
    public const string ToolCount = "toolCount";
    public const string CapabilityPackCount = "capabilityPackCount";
    public const string CapabilityPackDiagnosticCount = "capabilityPackDiagnosticCount";
    public const string CapabilityPackWarningCount = "capabilityPackWarningCount";
}

/// <summary>
/// 描述当前 Kernel 组合对 Host 暴露了哪些诊断能力。
/// </summary>
public sealed record AgentKernelDiagnosticCapabilities(
    bool SupportsRunSummaries,
    bool SupportsRunSnapshots,
    bool SupportsRunTimelines,
    bool SupportsApprovals,
    bool SupportsArtifacts,
    bool SupportsToolExecutionAudit,
    bool SupportsModelInvocationAudit,
    bool SupportsOrchestrationEvents,
    bool SupportsMemoryIngestion,
    bool SupportsMemoryAccessAudit,
    bool SupportsRunJobs);

/// <summary>
/// 描述当前 Kernel 组合对 Host 暴露的通用功能面。
/// </summary>
public sealed record AgentKernelHostCapabilities(
    bool SupportsRun,
    bool SupportsRunPreflight,
    bool SupportsSafeRun,
    bool SupportsSafeStreamingRun,
    bool SupportsToolUsePreflight,
    bool SupportsHostTurnInput,
    bool SupportsEventStreaming,
    bool SupportsModelTokenStreaming,
    bool SupportsApprovalResume,
    bool SupportsApprovalResumePreflight,
    bool SupportsSafeApprovalResume,
    bool SupportsSafeStreamingApprovalResume,
    bool SupportsRunControl,
    bool SupportsRunControlPreflight,
    bool SupportsSafeRunControl,
    bool SupportsBackgroundJobs,
    bool SupportsBackgroundJobSubmissionPreflight,
    bool SupportsBackgroundJobControlPreflight,
    bool SupportsSafeBackgroundJobSubmission,
    bool SupportsSafeBackgroundJobControl,
    bool SupportsSnapshots,
    bool SupportsTimelines,
    bool SupportsArtifacts,
    bool SupportsMemoryDocuments,
    bool SupportsMemoryIngestion,
    bool SupportsToolExecutionAudit,
    bool SupportsModelInvocationAudit,
    bool SupportsOrchestrationEvents,
    bool SupportsHostAttachments,
    bool SupportsModelRequestPreflight);

/// <summary>
/// Host 可枚举的单项 Kernel 功能。
/// </summary>
public sealed record AgentKernelHostFeature(
    string FeatureId,
    string DisplayName,
    string Category,
    bool IsSupported,
    string? Description = null,
    string? DisabledReason = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Metadata keys used to describe relationships between host features.
/// </summary>
public static class AgentKernelHostFeatureMetadataKeys
{
    public const string SafeFeatureId = "safeFeatureId";
    public const string PreflightFeatureId = "preflightFeatureId";
    public const string DirectFeatureId = "directFeatureId";
}

/// <summary>
/// Kernel Host 功能项的稳定标识。
/// </summary>
public static class AgentKernelHostFeatureIds
{
    public const string RuntimeRun = "runtime.run";
    public const string RuntimeRunPreflight = "runtime.run-preflight";
    public const string RuntimeSafeRun = "runtime.safe-run";
    public const string RuntimeSafeStreamingRun = "runtime.safe-streaming-run";
    public const string ToolUsePreflight = "tool.use-preflight";
    public const string RuntimeHostTurnInput = "runtime.host-turn-input";
    public const string RuntimeEventStreaming = "runtime.event-streaming";
    public const string RuntimeModelTokenStreaming = "runtime.model-token-streaming";
    public const string RuntimeApprovalResume = "runtime.approval-resume";
    public const string RuntimeApprovalResumePreflight = "runtime.approval-resume-preflight";
    public const string RuntimeSafeApprovalResume = "runtime.safe-approval-resume";
    public const string RuntimeSafeStreamingApprovalResume = "runtime.safe-streaming-approval-resume";
    public const string RuntimeRunControl = "runtime.run-control";
    public const string RuntimeRunControlPreflight = "runtime.run-control-preflight";
    public const string RuntimeSafeRunControl = "runtime.safe-run-control";
    public const string RuntimeBackgroundJobs = "runtime.background-jobs";
    public const string RuntimeBackgroundJobSubmissionPreflight = "runtime.background-job-submission-preflight";
    public const string RuntimeBackgroundJobControlPreflight = "runtime.background-job-control-preflight";
    public const string RuntimeSafeBackgroundJobSubmission = "runtime.safe-background-job-submission";
    public const string RuntimeSafeBackgroundJobControl = "runtime.safe-background-job-control";
    public const string ModelRequestPreflight = "model.request-preflight";
    public const string DiagnosticsSnapshots = "diagnostics.snapshots";
    public const string DiagnosticsTimelines = "diagnostics.timelines";
    public const string StorageArtifacts = "storage.artifacts";
    public const string MemoryDocuments = "memory.documents";
    public const string MemoryIngestion = "memory.ingestion";
    public const string AuditToolExecution = "audit.tool-execution";
    public const string AuditModelInvocation = "audit.model-invocation";
    public const string AuditOrchestrationEvents = "audit.orchestration-events";
    public const string InputHostAttachments = "input.host-attachments";
}

/// <summary>
/// Kernel Host 功能项的稳定分类。
/// </summary>
public static class AgentKernelHostFeatureCategories
{
    public const string Runtime = "runtime";
    public const string Streaming = "streaming";
    public const string Diagnostics = "diagnostics";
    public const string Storage = "storage";
    public const string Memory = "memory";
    public const string Audit = "audit";
    public const string Input = "input";
    public const string Model = "model";
    public const string Tool = "tool";
}

/// <summary>
/// Host 启动或装配时声明的 Kernel 功能需求。
/// </summary>
public sealed record AgentKernelHostFeatureRequirement(
    string FeatureId,
    bool Required = true);

/// <summary>
/// Kernel 功能兼容性检查中的单项问题。
/// </summary>
public sealed record AgentKernelHostCompatibilityIssue(
    string FeatureId,
    bool Required,
    string Message,
    string? Code = null);

/// <summary>
/// Host 功能兼容性问题的稳定状态码。
/// </summary>
public static class AgentKernelHostCompatibilityIssueCodes
{
    public const string FeatureMissing = "host-compatibility.feature-missing";
    public const string FeatureUnsupported = "host-compatibility.feature-unsupported";
}

/// <summary>
/// Host 对当前 Kernel 组合的功能兼容性检查结果。
/// </summary>
public sealed record AgentKernelHostCompatibilityReport(
    bool IsCompatible,
    IReadOnlyList<AgentKernelHostCompatibilityIssue> MissingRequiredFeatures,
    IReadOnlyList<AgentKernelHostCompatibilityIssue> MissingOptionalFeatures);

/// <summary>
/// Host 根据 Kernel 描述选择某个功能入口后的路由结果。
/// </summary>
public sealed record AgentKernelHostFeatureRoute(
    string RequestedFeatureId,
    bool CanInvoke,
    AgentKernelHostFeature? RequestedFeature,
    AgentKernelHostFeature? InvocationFeature,
    AgentKernelHostFeature? DirectFeature,
    AgentKernelHostFeature? PreflightFeature,
    bool UsesSafeFeature,
    string? Message = null,
    string? Code = null);

/// <summary>
/// Host 功能路由结果的稳定状态码。
/// </summary>
public static class AgentKernelHostFeatureRouteCodes
{
    public const string ReadySafe = "host-feature-route.ready-safe";
    public const string ReadyDirect = "host-feature-route.ready-direct";
    public const string InvalidFeatureId = "host-feature-route.invalid-feature-id";
    public const string FeatureMissing = "host-feature-route.feature-missing";
    public const string FeatureUnsupported = "host-feature-route.feature-unsupported";
    public const string SafeFeatureRequired = "host-feature-route.safe-feature-required";
    public const string RelatedFeatureUnavailable = "host-feature-route.related-feature-unavailable";
}

/// <summary>
/// Host 选择功能调用入口时使用的路由策略。
/// </summary>
public sealed record AgentKernelHostFeatureRouteOptions(
    bool PreferSafeFeature = true,
    bool RequireSafeFeature = false)
{
    public static AgentKernelHostFeatureRouteOptions Default { get; } = new();
}

/// <summary>
/// Host 根据一组功能需求选择推荐调用入口后的汇总结果。
/// </summary>
public sealed record AgentKernelHostFeatureRoutingReport(
    bool CanInvokeRequiredFeatures,
    IReadOnlyList<AgentKernelHostFeatureRoute> Routes,
    IReadOnlyList<AgentKernelHostFeatureRoute> UnavailableRequiredRoutes,
    IReadOnlyList<AgentKernelHostFeatureRoute> UnavailableOptionalRoutes);

/// <summary>
/// Host 就绪性评估项的严重级别。
/// </summary>
public enum AgentKernelHostReadinessSeverity
{
    Error = 0,
    Warning = 1
}

/// <summary>
/// Host 就绪性评估中的单项阻断原因。
/// </summary>
public sealed record AgentKernelHostReadinessIssue(
    string Code,
    string Message,
    string? FeatureId = null,
    AgentKernelHostReadinessSeverity Severity = AgentKernelHostReadinessSeverity.Error);

/// <summary>
/// Host 就绪性评估阻断原因的稳定状态码。
/// </summary>
public static class AgentKernelHostReadinessIssueCodes
{
    public const string HealthError = "host-readiness.health-error";
    public const string HealthWarning = "host-readiness.health-warning";
    public const string RequiredFeatureIncompatible = "host-readiness.required-feature-incompatible";
    public const string RequiredRouteUnavailable = "host-readiness.required-route-unavailable";
    public const string OptionalFeatureIncompatible = "host-readiness.optional-feature-incompatible";
    public const string OptionalRouteUnavailable = "host-readiness.optional-route-unavailable";
}

/// <summary>
/// Host 就绪性评估策略。
/// </summary>
public sealed record AgentKernelHostReadinessOptions(
    AgentKernelHostFeatureRouteOptions? RouteOptions = null,
    bool TreatHealthWarningAsNotReady = false)
{
    public static AgentKernelHostReadinessOptions Default { get; } = new();

    public AgentKernelHostFeatureRouteOptions EffectiveRouteOptions =>
        RouteOptions ?? AgentKernelHostFeatureRouteOptions.Default;
}

/// <summary>
/// Host 启动或装配前对当前 Kernel 组合做出的就绪性评估。
/// </summary>
public sealed record AgentKernelHostReadinessReport(
    bool IsReady,
    AgentKernelHealth Health,
    AgentKernelDescriptor Descriptor,
    AgentKernelHostCompatibilityReport Compatibility,
    AgentKernelHostFeatureRoutingReport Routing,
    IReadOnlyList<AgentKernelHostReadinessIssue> Issues = null!,
    IReadOnlyList<AgentKernelHostReadinessIssue> Warnings = null!,
    IReadOnlyList<AgentKernelHostFeatureRequirement> Requirements = null!,
    DateTimeOffset EvaluatedAtUtc = default,
    AgentKernelHostReadinessOptions? Options = null);

/// <summary>
/// 面向 Host 的 Kernel 能力描述，用于启动摘要、UI 能力浏览和 SDK 发现。
/// </summary>
public sealed record AgentKernelDescriptor(
    string KernelName,
    string? KernelVersion,
    DateTimeOffset GeneratedAtUtc,
    ModelClientCapabilities ModelCapabilities,
    AgentKernelDiagnosticCapabilities DiagnosticCapabilities,
    AgentKernelHostCapabilities HostCapabilities,
    IReadOnlyList<AgentKernelHostFeature> HostFeatures,
    IReadOnlyList<CapabilityPackHealth> CapabilityPacks,
    IReadOnlyList<CapabilityDefinition> Capabilities,
    IReadOnlyList<ToolDefinition> Tools,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// AgentKernelDescriptor 的 Host 兼容性辅助方法。
/// </summary>
public static class AgentKernelDescriptorExtensions
{
    /// <summary>
    /// 按稳定功能标识查找 Host 声明的功能项。
    /// </summary>
    public static bool TryGetHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        out AgentKernelHostFeature? feature)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        feature = null;

        if (string.IsNullOrWhiteSpace(featureId))
        {
            return false;
        }

        feature = descriptor.HostFeatures.FirstOrDefault(candidate =>
            string.Equals(candidate.FeatureId, featureId, StringComparison.OrdinalIgnoreCase));
        return feature is not null;
    }

    /// <summary>
    /// 按稳定功能标识查找当前可用的 Host 功能项。
    /// </summary>
    public static bool TryGetSupportedHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        out AgentKernelHostFeature? feature)
    {
        if (!descriptor.TryGetHostFeature(featureId, out AgentKernelHostFeature? declaredFeature) ||
            declaredFeature is null ||
            !declaredFeature.IsSupported)
        {
            feature = null;
            return false;
        }

        feature = declaredFeature;
        return true;
    }

    /// <summary>
    /// 查找某个直接功能项推荐使用的安全封装功能项。
    /// </summary>
    public static bool TryGetSafeHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        out AgentKernelHostFeature? safeFeature)
    {
        return descriptor.TryGetSupportedRelatedHostFeature(
            featureId,
            AgentKernelHostFeatureMetadataKeys.SafeFeatureId,
            out safeFeature);
    }

    /// <summary>
    /// 查找某个安全功能项依赖的预检功能项。
    /// </summary>
    public static bool TryGetPreflightHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        out AgentKernelHostFeature? preflightFeature)
    {
        return descriptor.TryGetSupportedRelatedHostFeature(
            featureId,
            AgentKernelHostFeatureMetadataKeys.PreflightFeatureId,
            out preflightFeature);
    }

    /// <summary>
    /// 查找某个安全功能项封装的直接功能项。
    /// </summary>
    public static bool TryGetDirectHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        out AgentKernelHostFeature? directFeature)
    {
        return descriptor.TryGetSupportedRelatedHostFeature(
            featureId,
            AgentKernelHostFeatureMetadataKeys.DirectFeatureId,
            out directFeature);
    }

    /// <summary>
    /// 为 Host 选择某个功能的推荐调用入口；默认优先选择可用的安全封装入口。
    /// </summary>
    public static AgentKernelHostFeatureRoute SelectHostFeatureRoute(
        this AgentKernelDescriptor descriptor,
        string featureId,
        bool preferSafeFeature = true)
    {
        return descriptor.SelectHostFeatureRoute(
            featureId,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature));
    }

    /// <summary>
    /// 为 Host 选择某个功能的推荐调用入口。
    /// </summary>
    public static AgentKernelHostFeatureRoute SelectHostFeatureRoute(
        this AgentKernelDescriptor descriptor,
        string featureId,
        AgentKernelHostFeatureRouteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        options ??= AgentKernelHostFeatureRouteOptions.Default;
        bool preferSafeFeature = options.PreferSafeFeature || options.RequireSafeFeature;

        if (string.IsNullOrWhiteSpace(featureId))
        {
            return new AgentKernelHostFeatureRoute(
                featureId,
                CanInvoke: false,
                RequestedFeature: null,
                InvocationFeature: null,
                DirectFeature: null,
                PreflightFeature: null,
                UsesSafeFeature: false,
                "Feature id is required.",
                AgentKernelHostFeatureRouteCodes.InvalidFeatureId);
        }

        if (!descriptor.TryGetHostFeature(featureId, out AgentKernelHostFeature? requestedFeature) ||
            requestedFeature is null)
        {
            return new AgentKernelHostFeatureRoute(
                featureId,
                CanInvoke: false,
                RequestedFeature: null,
                InvocationFeature: null,
                DirectFeature: null,
                PreflightFeature: null,
                UsesSafeFeature: false,
                $"Kernel descriptor does not declare feature '{featureId}'.",
                AgentKernelHostFeatureRouteCodes.FeatureMissing);
        }

        if (preferSafeFeature &&
            descriptor.TryGetSafeHostFeature(featureId, out AgentKernelHostFeature? safeFeature) &&
            safeFeature is not null)
        {
            AgentKernelHostFeature? preflightFeature = TryGetRouteRelatedFeature(
                descriptor,
                safeFeature,
                AgentKernelHostFeatureMetadataKeys.PreflightFeatureId,
                requireSupported: true,
                out string? preflightIssue);

            return new AgentKernelHostFeatureRoute(
                featureId,
                CanInvoke: preflightIssue is null,
                RequestedFeature: requestedFeature,
                InvocationFeature: safeFeature,
                DirectFeature: requestedFeature,
                PreflightFeature: preflightFeature,
                UsesSafeFeature: true,
                preflightIssue,
                preflightIssue is null
                    ? AgentKernelHostFeatureRouteCodes.ReadySafe
                    : AgentKernelHostFeatureRouteCodes.RelatedFeatureUnavailable);
        }

        if (options.RequireSafeFeature && !IsSafeInvocationFeature(requestedFeature))
        {
            return new AgentKernelHostFeatureRoute(
                featureId,
                CanInvoke: false,
                RequestedFeature: requestedFeature,
                InvocationFeature: null,
                DirectFeature: null,
                PreflightFeature: null,
                UsesSafeFeature: false,
                $"Kernel feature '{featureId}' requires a supported safe feature.",
                AgentKernelHostFeatureRouteCodes.SafeFeatureRequired);
        }

        if (!requestedFeature.IsSupported)
        {
            return new AgentKernelHostFeatureRoute(
                featureId,
                CanInvoke: false,
                RequestedFeature: requestedFeature,
                InvocationFeature: null,
                DirectFeature: null,
                PreflightFeature: null,
                UsesSafeFeature: false,
                requestedFeature.DisabledReason ?? $"Kernel feature '{featureId}' is not supported.",
                AgentKernelHostFeatureRouteCodes.FeatureUnsupported);
        }

        AgentKernelHostFeature? directFeature = TryGetRouteRelatedFeature(
            descriptor,
            requestedFeature,
            AgentKernelHostFeatureMetadataKeys.DirectFeatureId,
            requireSupported: true,
            out string? directIssue);
        AgentKernelHostFeature? preflight = TryGetRouteRelatedFeature(
            descriptor,
            requestedFeature,
            AgentKernelHostFeatureMetadataKeys.PreflightFeatureId,
            requireSupported: true,
            out string? preflightIssueForDirect);
        bool usesSafeFeature = directFeature is not null || preflight is not null;
        string? routeIssue = directIssue ?? preflightIssueForDirect;

        return new AgentKernelHostFeatureRoute(
            featureId,
            CanInvoke: routeIssue is null,
            RequestedFeature: requestedFeature,
            InvocationFeature: requestedFeature,
            DirectFeature: directFeature,
            PreflightFeature: preflight,
            UsesSafeFeature: usesSafeFeature,
            routeIssue,
            routeIssue is null
                ? usesSafeFeature
                    ? AgentKernelHostFeatureRouteCodes.ReadySafe
                    : AgentKernelHostFeatureRouteCodes.ReadyDirect
                : AgentKernelHostFeatureRouteCodes.RelatedFeatureUnavailable);
    }

    /// <summary>
    /// 为 Host 批量选择多个功能的推荐调用入口。
    /// </summary>
    public static IReadOnlyList<AgentKernelHostFeatureRoute> SelectHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<string> featureIds,
        bool preferSafeFeature = true)
    {
        return descriptor.SelectHostFeatureRoutes(
            featureIds,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature));
    }

    /// <summary>
    /// 为 Host 批量选择多个功能的推荐调用入口。
    /// </summary>
    public static IReadOnlyList<AgentKernelHostFeatureRoute> SelectHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<string> featureIds,
        AgentKernelHostFeatureRouteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(featureIds);
        options ??= AgentKernelHostFeatureRouteOptions.Default;

        HashSet<string> seenFeatureIds = new(StringComparer.OrdinalIgnoreCase);
        List<AgentKernelHostFeatureRoute> routes = new();

        foreach (string featureId in featureIds)
        {
            if (string.IsNullOrWhiteSpace(featureId) ||
                !seenFeatureIds.Add(featureId))
            {
                continue;
            }

            routes.Add(descriptor.SelectHostFeatureRoute(featureId, options));
        }

        return routes;
    }

    /// <summary>
    /// 为 Host 按功能需求批量选择推荐调用入口，并汇总必需与可选能力的不可用项。
    /// </summary>
    public static AgentKernelHostFeatureRoutingReport PlanHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        bool preferSafeFeature = true)
    {
        return descriptor.PlanHostFeatureRoutes(
            requirements,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature));
    }

    /// <summary>
    /// 为 Host 按必需功能标识批量选择推荐调用入口，并汇总不可用项。
    /// </summary>
    public static AgentKernelHostFeatureRoutingReport PlanHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<string> requiredFeatureIds,
        bool preferSafeFeature = true)
    {
        return descriptor.PlanHostFeatureRoutes(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature));
    }

    /// <summary>
    /// 为 Host 按必需功能标识批量选择推荐调用入口，并汇总不可用项。
    /// </summary>
    public static AgentKernelHostFeatureRoutingReport PlanHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<string> requiredFeatureIds,
        AgentKernelHostFeatureRouteOptions? options)
    {
        return descriptor.PlanHostFeatureRoutes(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            options);
    }

    /// <summary>
    /// 为 Host 按功能需求批量选择推荐调用入口，并汇总必需与可选能力的不可用项。
    /// </summary>
    public static AgentKernelHostFeatureRoutingReport PlanHostFeatureRoutes(
        this AgentKernelDescriptor descriptor,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        AgentKernelHostFeatureRouteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(requirements);
        options ??= AgentKernelHostFeatureRouteOptions.Default;

        HashSet<string> seenRequirementIds = new(StringComparer.OrdinalIgnoreCase);
        List<AgentKernelHostFeatureRoute> routes = new();
        List<AgentKernelHostFeatureRoute> unavailableRequiredRoutes = new();
        List<AgentKernelHostFeatureRoute> unavailableOptionalRoutes = new();

        foreach (AgentKernelHostFeatureRequirement requirement in requirements)
        {
            if (string.IsNullOrWhiteSpace(requirement.FeatureId) ||
                !seenRequirementIds.Add(requirement.FeatureId))
            {
                continue;
            }

            AgentKernelHostFeatureRoute route = descriptor.SelectHostFeatureRoute(
                requirement.FeatureId,
                options);
            routes.Add(route);

            if (route.CanInvoke)
            {
                continue;
            }

            if (requirement.Required)
            {
                unavailableRequiredRoutes.Add(route);
            }
            else
            {
                unavailableOptionalRoutes.Add(route);
            }
        }

        return new AgentKernelHostFeatureRoutingReport(
            unavailableRequiredRoutes.Count == 0,
            routes,
            unavailableRequiredRoutes,
            unavailableOptionalRoutes);
    }

    /// <summary>
    /// 检查当前 Kernel 描述是否满足 Host 声明的功能需求。
    /// </summary>
    public static AgentKernelHostCompatibilityReport CheckHostCompatibility(
        this AgentKernelDescriptor descriptor,
        IEnumerable<string> requiredFeatureIds)
    {
        return descriptor.CheckHostCompatibility(
            CreateRequiredFeatureRequirements(requiredFeatureIds));
    }

    /// <summary>
    /// 检查当前 Kernel 描述是否满足 Host 声明的功能需求。
    /// </summary>
    public static AgentKernelHostCompatibilityReport CheckHostCompatibility(
        this AgentKernelDescriptor descriptor,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(requirements);

        Dictionary<string, AgentKernelHostFeature> featuresById = descriptor.HostFeatures
            .GroupBy(feature => feature.FeatureId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenRequirementIds = new(StringComparer.OrdinalIgnoreCase);
        List<AgentKernelHostCompatibilityIssue> missingRequired = new();
        List<AgentKernelHostCompatibilityIssue> missingOptional = new();

        foreach (AgentKernelHostFeatureRequirement requirement in requirements)
        {
            if (string.IsNullOrWhiteSpace(requirement.FeatureId) ||
                !seenRequirementIds.Add(requirement.FeatureId))
            {
                continue;
            }

            if (featuresById.TryGetValue(requirement.FeatureId, out AgentKernelHostFeature? feature) &&
                feature.IsSupported)
            {
                continue;
            }

            AgentKernelHostCompatibilityIssue issue = CreateCompatibilityIssue(
                requirement,
                feature);
            if (requirement.Required)
            {
                missingRequired.Add(issue);
            }
            else
            {
                missingOptional.Add(issue);
            }
        }

        return new AgentKernelHostCompatibilityReport(
            missingRequired.Count == 0,
            missingRequired,
            missingOptional);
    }

    private static IReadOnlyList<AgentKernelHostFeatureRequirement> CreateRequiredFeatureRequirements(
        IEnumerable<string> featureIds)
    {
        ArgumentNullException.ThrowIfNull(featureIds);
        return featureIds
            .Where(featureId => !string.IsNullOrWhiteSpace(featureId))
            .Select(featureId => new AgentKernelHostFeatureRequirement(featureId))
            .ToArray();
    }

    private static AgentKernelHostCompatibilityIssue CreateCompatibilityIssue(
        AgentKernelHostFeatureRequirement requirement,
        AgentKernelHostFeature? feature)
    {
        if (feature is null)
        {
            return new AgentKernelHostCompatibilityIssue(
                requirement.FeatureId,
                requirement.Required,
                $"Kernel descriptor does not declare feature '{requirement.FeatureId}'.",
                AgentKernelHostCompatibilityIssueCodes.FeatureMissing);
        }

        return new AgentKernelHostCompatibilityIssue(
            requirement.FeatureId,
            requirement.Required,
            feature.DisabledReason ?? $"Kernel feature '{requirement.FeatureId}' is not supported.",
            AgentKernelHostCompatibilityIssueCodes.FeatureUnsupported);
    }

    private static bool TryGetSupportedRelatedHostFeature(
        this AgentKernelDescriptor descriptor,
        string featureId,
        string metadataKey,
        out AgentKernelHostFeature? relatedFeature)
    {
        relatedFeature = null;

        if (!descriptor.TryGetHostFeature(featureId, out AgentKernelHostFeature? feature) ||
            feature is null ||
            feature.Metadata is null ||
            !feature.Metadata.TryGetValue(metadataKey, out string? relatedFeatureId) ||
            string.IsNullOrWhiteSpace(relatedFeatureId))
        {
            return false;
        }

        return descriptor.TryGetSupportedHostFeature(relatedFeatureId, out relatedFeature);
    }

    private static bool IsSafeInvocationFeature(AgentKernelHostFeature feature)
    {
        return feature.Metadata is not null &&
            (feature.Metadata.ContainsKey(AgentKernelHostFeatureMetadataKeys.DirectFeatureId) ||
                feature.Metadata.ContainsKey(AgentKernelHostFeatureMetadataKeys.PreflightFeatureId));
    }

    private static AgentKernelHostFeature? TryGetRouteRelatedFeature(
        AgentKernelDescriptor descriptor,
        AgentKernelHostFeature feature,
        string metadataKey,
        bool requireSupported,
        out string? issue)
    {
        issue = null;

        if (feature.Metadata is null ||
            !feature.Metadata.TryGetValue(metadataKey, out string? relatedFeatureId) ||
            string.IsNullOrWhiteSpace(relatedFeatureId))
        {
            return null;
        }

        if (!descriptor.TryGetHostFeature(relatedFeatureId, out AgentKernelHostFeature? relatedFeature) ||
            relatedFeature is null)
        {
            issue = $"Kernel descriptor does not declare related feature '{relatedFeatureId}'.";
            return null;
        }

        if (requireSupported && !relatedFeature.IsSupported)
        {
            issue = relatedFeature.DisabledReason ?? $"Kernel feature '{relatedFeatureId}' is not supported.";
        }

        return relatedFeature;
    }
}

/// <summary>
/// Kernel 诊断与能力发现接口。
/// Host 可以依赖这个抽象获取健康状态和能力描述，而不必依赖具体 Kernel 实现类。
/// </summary>
public interface IAgentKernelDiagnostics
{
    /// <summary>
    /// 获取当前 Kernel 组合的健康摘要。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Kernel 健康摘要。</returns>
    Task<AgentKernelHealth> GetHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取当前 Kernel 组合的能力描述。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>Kernel 能力描述。</returns>
    Task<AgentKernelDescriptor> GetDescriptorAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// IAgentKernelDiagnostics 的 Host 兼容性辅助方法。
/// </summary>
public static class AgentKernelDiagnosticsExtensions
{
    /// <summary>
    /// 获取 Kernel 描述并为 Host 选择某个功能的推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoute> SelectHostFeatureRouteAsync(
        this IAgentKernelDiagnostics diagnostics,
        string featureId,
        bool preferSafeFeature = true,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.SelectHostFeatureRouteAsync(
            featureId,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature),
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 选择某个功能的推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoute> SelectHostFeatureRouteAsync(
        this IAgentKernelDiagnostics diagnostics,
        string featureId,
        AgentKernelHostFeatureRouteOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync(cancellationToken);
        return descriptor.SelectHostFeatureRoute(featureId, options);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 批量选择多个功能的推荐调用入口。
    /// </summary>
    public static async Task<IReadOnlyList<AgentKernelHostFeatureRoute>> SelectHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> featureIds,
        bool preferSafeFeature = true,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.SelectHostFeatureRoutesAsync(
            featureIds,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature),
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 批量选择多个功能的推荐调用入口。
    /// </summary>
    public static async Task<IReadOnlyList<AgentKernelHostFeatureRoute>> SelectHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> featureIds,
        AgentKernelHostFeatureRouteOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync(cancellationToken);
        return descriptor.SelectHostFeatureRoutes(featureIds, options);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 按功能需求批量选择推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoutingReport> PlanHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> requiredFeatureIds,
        bool preferSafeFeature = true,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.PlanHostFeatureRoutesAsync(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature),
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 按必需功能标识批量选择推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoutingReport> PlanHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> requiredFeatureIds,
        AgentKernelHostFeatureRouteOptions? options,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.PlanHostFeatureRoutesAsync(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            options,
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 按功能需求批量选择推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoutingReport> PlanHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        bool preferSafeFeature = true,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.PlanHostFeatureRoutesAsync(
            requirements,
            new AgentKernelHostFeatureRouteOptions(preferSafeFeature),
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并为 Host 按功能需求批量选择推荐调用入口。
    /// </summary>
    public static async Task<AgentKernelHostFeatureRoutingReport> PlanHostFeatureRoutesAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        AgentKernelHostFeatureRouteOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync(cancellationToken);
        return descriptor.PlanHostFeatureRoutes(requirements, options);
    }

    /// <summary>
    /// 获取健康状态和 Kernel 描述，并评估当前 Kernel 组合是否满足 Host 启动需求。
    /// </summary>
    public static async Task<AgentKernelHostReadinessReport> AssessHostReadinessAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> requiredFeatureIds,
        AgentKernelHostFeatureRouteOptions? routeOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requiredFeatureIds);
        return await diagnostics.AssessHostReadinessAsync(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            routeOptions,
            cancellationToken);
    }

    /// <summary>
    /// 获取健康状态和 Kernel 描述，并评估当前 Kernel 组合是否满足 Host 启动需求。
    /// </summary>
    public static async Task<AgentKernelHostReadinessReport> AssessHostReadinessAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> requiredFeatureIds,
        AgentKernelHostReadinessOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requiredFeatureIds);
        return await diagnostics.AssessHostReadinessAsync(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            options,
            cancellationToken);
    }

    /// <summary>
    /// 获取健康状态和 Kernel 描述，并评估当前 Kernel 组合是否满足 Host 启动需求。
    /// </summary>
    public static async Task<AgentKernelHostReadinessReport> AssessHostReadinessAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        AgentKernelHostFeatureRouteOptions? routeOptions = null,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.AssessHostReadinessAsync(
            requirements,
            new AgentKernelHostReadinessOptions(routeOptions),
            cancellationToken);
    }

    /// <summary>
    /// 获取健康状态和 Kernel 描述，并评估当前 Kernel 组合是否满足 Host 启动需求。
    /// </summary>
    public static async Task<AgentKernelHostReadinessReport> AssessHostReadinessAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        AgentKernelHostReadinessOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(requirements);
        options ??= AgentKernelHostReadinessOptions.Default;
        AgentKernelHostFeatureRequirement[] materializedRequirements = requirements.ToArray();

        AgentKernelHealth health = await diagnostics.GetHealthAsync(cancellationToken);
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync(cancellationToken);
        AgentKernelHostCompatibilityReport compatibility = descriptor.CheckHostCompatibility(materializedRequirements);
        AgentKernelHostFeatureRoutingReport routing = descriptor.PlanHostFeatureRoutes(
            materializedRequirements,
            options.EffectiveRouteOptions);
        IReadOnlyList<AgentKernelHostReadinessIssue> issues = CreateReadinessIssues(
            health,
            compatibility,
            routing,
            options);
        IReadOnlyList<AgentKernelHostReadinessIssue> warnings = CreateReadinessWarnings(
            health,
            compatibility,
            routing,
            options);

        return new AgentKernelHostReadinessReport(
            issues.Count == 0,
            health,
            descriptor,
            compatibility,
            routing,
            issues,
            warnings,
            materializedRequirements,
            DateTimeOffset.UtcNow,
            options);
    }

    /// <summary>
    /// 获取 Kernel 描述并检查它是否满足 Host 声明的功能需求。
    /// </summary>
    public static async Task<AgentKernelHostCompatibilityReport> CheckHostCompatibilityAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<string> requiredFeatureIds,
        CancellationToken cancellationToken = default)
    {
        return await diagnostics.CheckHostCompatibilityAsync(
            CreateRequiredFeatureRequirements(requiredFeatureIds),
            cancellationToken);
    }

    /// <summary>
    /// 获取 Kernel 描述并检查它是否满足 Host 声明的功能需求。
    /// </summary>
    public static async Task<AgentKernelHostCompatibilityReport> CheckHostCompatibilityAsync(
        this IAgentKernelDiagnostics diagnostics,
        IEnumerable<AgentKernelHostFeatureRequirement> requirements,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        AgentKernelDescriptor descriptor = await diagnostics.GetDescriptorAsync(cancellationToken);
        return descriptor.CheckHostCompatibility(requirements);
    }

    private static IReadOnlyList<AgentKernelHostFeatureRequirement> CreateRequiredFeatureRequirements(
        IEnumerable<string> featureIds)
    {
        return featureIds
            .Where(featureId => !string.IsNullOrWhiteSpace(featureId))
            .Select(featureId => new AgentKernelHostFeatureRequirement(featureId))
            .ToArray();
    }

    private static IReadOnlyList<AgentKernelHostReadinessIssue> CreateReadinessIssues(
        AgentKernelHealth health,
        AgentKernelHostCompatibilityReport compatibility,
        AgentKernelHostFeatureRoutingReport routing,
        AgentKernelHostReadinessOptions options)
    {
        List<AgentKernelHostReadinessIssue> issues = new();

        if (health.Status == AgentKernelHealthStatus.Error)
        {
            issues.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.HealthError,
                "Kernel health status is Error."));
        }
        else if (health.Status == AgentKernelHealthStatus.Warning &&
            options.TreatHealthWarningAsNotReady)
        {
            issues.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.HealthWarning,
                "Kernel health status is Warning."));
        }

        foreach (AgentKernelHostCompatibilityIssue issue in compatibility.MissingRequiredFeatures)
        {
            issues.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.RequiredFeatureIncompatible,
                issue.Message,
                issue.FeatureId));
        }

        foreach (AgentKernelHostFeatureRoute route in routing.UnavailableRequiredRoutes)
        {
            issues.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.RequiredRouteUnavailable,
                route.Message ?? $"Kernel feature '{route.RequestedFeatureId}' cannot be invoked.",
                route.RequestedFeatureId));
        }

        return issues;
    }

    private static IReadOnlyList<AgentKernelHostReadinessIssue> CreateReadinessWarnings(
        AgentKernelHealth health,
        AgentKernelHostCompatibilityReport compatibility,
        AgentKernelHostFeatureRoutingReport routing,
        AgentKernelHostReadinessOptions options)
    {
        List<AgentKernelHostReadinessIssue> warnings = new();

        if (health.Status == AgentKernelHealthStatus.Warning &&
            !options.TreatHealthWarningAsNotReady)
        {
            warnings.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.HealthWarning,
                "Kernel health status is Warning.",
                Severity: AgentKernelHostReadinessSeverity.Warning));
        }

        foreach (AgentKernelHostCompatibilityIssue issue in compatibility.MissingOptionalFeatures)
        {
            warnings.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.OptionalFeatureIncompatible,
                issue.Message,
                issue.FeatureId,
                AgentKernelHostReadinessSeverity.Warning));
        }

        foreach (AgentKernelHostFeatureRoute route in routing.UnavailableOptionalRoutes)
        {
            warnings.Add(new AgentKernelHostReadinessIssue(
                AgentKernelHostReadinessIssueCodes.OptionalRouteUnavailable,
                route.Message ?? $"Optional kernel feature '{route.RequestedFeatureId}' cannot be invoked.",
                route.RequestedFeatureId,
                AgentKernelHostReadinessSeverity.Warning));
        }

        return warnings;
    }
}

/// <summary>
/// 面向 Host 的运行摘要查询条件。
/// </summary>
public sealed record AgentRunSummaryQuery(
    string? SessionId = null,
    string? AgentId = null,
    ConversationThreadStatus? Status = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    int Take = 100,
    bool IncludeLatestCheckpoint = true,
    bool IncludeControlSignal = true);

/// <summary>
/// 用于列表、队列、仪表盘和导航的轻量运行状态。
/// </summary>
public sealed record AgentRunSummary(
    ConversationThread Thread,
    WorkflowCheckpoint? LatestCheckpoint,
    AgentRunControlSignal? PendingControlSignal);

/// <summary>
/// 读取轻量运行摘要，但不拥有工作流行为。
/// </summary>
public interface IAgentRunSummaryReader
{
    Task<IReadOnlyList<AgentRunSummary>> QueryAsync(
        AgentRunSummaryQuery query,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 读取聚合诊断快照，但不拥有任何工作流行为。
/// </summary>
public interface IAgentRunSnapshotReader
{
    Task<AgentRunSnapshot> GetSnapshotAsync(
        AgentRunSnapshotRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 面向 Host 的可回放时间线条目类型。
/// </summary>
public enum AgentRunTimelineItemKind
{
    Message = 0,
    OrchestrationEvent = 1,
    ToolExecution = 2,
    Checkpoint = 3,
    ControlSignal = 4,
    Artifact = 5,
    RunEvent = 6,
    ModelEvent = 7,
    ToolEvent = 8,
    ApprovalEvent = 9,
    JobEvent = 10,
    Plan = 11,
    PlanCheckpoint = 12
}

/// <summary>
/// 可回放工作流时间线的查询条件。
/// </summary>
public sealed record AgentRunTimelineRequest(
    string ThreadId,
    int Take = 200,
    bool IncludeMessages = true,
    bool IncludeEvents = true,
    bool IncludeToolExecutions = true,
    bool IncludeModelInvocations = true,
    bool IncludeLatestCheckpoint = true,
    bool IncludeControlSignal = true,
    bool IncludeArtifacts = true,
    bool IncludeLatestPlan = true,
    bool Ascending = true,
    DateTimeOffset? AfterUtc = null,
    string? AfterItemId = null);

/// <summary>
/// Agent 工作流回放时间线中的一条标准化条目。
/// </summary>
public sealed record AgentRunTimelineItem(
    string ItemId,
    AgentRunTimelineItemKind Kind,
    DateTimeOffset OccurredAtUtc,
    string? SessionId,
    string ThreadId,
    string? AgentId,
    string Title,
    string? Details = null,
    string? SourceType = null,
    string? SourceId = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// 用于诊断和 Host UI 的可回放工作流时间线。
/// </summary>
public sealed record AgentRunTimeline(
    string ThreadId,
    IReadOnlyList<AgentRunTimelineItem> Items,
    DateTimeOffset? NextAfterUtc = null,
    string? NextAfterItemId = null,
    bool HasMore = false);

/// <summary>
/// 读取标准化回放时间线，但不拥有工作流行为。
/// </summary>
public interface IAgentRunTimelineReader
{
    Task<AgentRunTimeline> GetTimelineAsync(
        AgentRunTimelineRequest request,
        CancellationToken cancellationToken = default);
}
