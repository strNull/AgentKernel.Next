using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

public sealed partial class AgentKernel
{
    public Task<AgentKernelHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        AgentKernelHealthComponent[] components =
        {
            RequiredComponent(AgentKernelComponentIds.Orchestrator, "Orchestrator", Orchestrator),
            RequiredComponent(AgentKernelComponentIds.Runtime, "Workflow runtime", Runtime),
            RequiredComponent(AgentKernelComponentIds.ConversationStore, "Conversation store", ConversationStore),
            RequiredComponent(AgentKernelComponentIds.ThreadStateStore, "Thread state store", ThreadStateStore),
            RequiredComponent(AgentKernelComponentIds.ApprovalStore, "Approval store", ApprovalStore),
            RequiredComponent(AgentKernelComponentIds.RunControlStore, "Run control store", RunControlStore),
            RequiredComponent(AgentKernelComponentIds.ToolCatalog, "Tool catalog", ToolCatalog, new Dictionary<string, string>
            {
                [AgentKernelDiagnosticsMetadataKeys.LoadedToolCount] = CapabilityPacks.Sum(pack => pack.Tools.Count).ToString()
            }),
            RequiredComponent(AgentKernelComponentIds.CapabilityRegistry, "Capability registry", CapabilityRegistry, new Dictionary<string, string>
            {
                [AgentKernelDiagnosticsMetadataKeys.CapabilityCount] = CapabilityRegistry.GetCapabilities().Count.ToString()
            }),
            RequiredComponent(AgentKernelComponentIds.PolicyEvaluator, "Policy evaluator", PolicyEvaluator),
            RequiredComponent(AgentKernelComponentIds.HostAdapter, "Host adapter", HostAdapter),
            RequiredComponent(AgentKernelComponentIds.SummaryReader, "Run summary reader", SummaryReader),
            RequiredComponent(AgentKernelComponentIds.SnapshotReader, "Run snapshot reader", SnapshotReader),
            RequiredComponent(AgentKernelComponentIds.TimelineReader, "Run timeline reader", TimelineReader),
            OptionalComponent(AgentKernelComponentIds.ToolExecutionAuditStore, "Tool execution audit store", ToolExecutionAuditStore),
            OptionalComponent(AgentKernelComponentIds.ModelInvocationAuditStore, "Model invocation audit store", ModelInvocationAuditStore),
            OptionalComponent(AgentKernelComponentIds.OrchestrationEventStore, "Orchestration event store", OrchestrationEventStore),
            OptionalComponent(AgentKernelComponentIds.ArtifactStore, "Artifact store", ArtifactStore),
            OptionalComponent(AgentKernelComponentIds.VectorMemoryStore, "Vector memory store", VectorMemoryStore),
            OptionalComponent(AgentKernelComponentIds.MemoryIngestionPipeline, "Memory ingestion pipeline", MemoryIngestionPipeline),
            OptionalComponent(AgentKernelComponentIds.MemoryAccessAuditStore, "Memory access audit store", MemoryAccessAuditStore),
            OptionalComponent(AgentKernelComponentIds.JobRunner, "Run job runner", JobRunner),
            OptionalComponent(AgentKernelComponentIds.JobScheduler, "Run job scheduler", JobScheduler)
        };

        AgentKernelHealthStatus status = ResolveKernelHealthStatus(components, CapabilityPackHealth);
        Dictionary<string, string> metadata = new()
        {
            [AgentKernelDiagnosticsMetadataKeys.CapabilityPackCount] = CapabilityPacks.Count.ToString(),
            [AgentKernelDiagnosticsMetadataKeys.CapabilityPackDiagnosticCount] = CapabilityPackDiagnostics.Count.ToString(),
            [AgentKernelDiagnosticsMetadataKeys.CapabilityPackWarningCount] = CapabilityPackWarnings.Count.ToString()
        };

        return Task.FromResult(new AgentKernelHealth(
            status,
            DateTimeOffset.UtcNow,
            ModelCapabilities,
            components,
            CapabilityPackHealth,
            metadata));
    }

    public Task<AgentKernelDescriptor> GetDescriptorAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        CapabilityDefinition[] capabilities = CapabilityRegistry.GetCapabilities()
            .OrderBy(capability => capability.CapabilityId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ToolDefinition[] tools = CapabilityPacks
            .Where(pack => pack.IsEnabled)
            .SelectMany(pack => pack.Tools)
            .OrderBy(tool => tool.ToolId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Dictionary<string, string> metadata = new()
        {
            [AgentKernelDiagnosticsMetadataKeys.CapabilityCount] = capabilities.Length.ToString(),
            [AgentKernelDiagnosticsMetadataKeys.ToolCount] = tools.Length.ToString(),
            [AgentKernelDiagnosticsMetadataKeys.CapabilityPackCount] = CapabilityPacks.Count.ToString(),
            [AgentKernelDiagnosticsMetadataKeys.CapabilityPackDiagnosticCount] = CapabilityPackDiagnostics.Count.ToString()
        };
        AgentKernelDiagnosticCapabilities diagnosticCapabilities = CreateDiagnosticCapabilities();
        AgentKernelHostCapabilities hostCapabilities = CreateHostCapabilities();

        return Task.FromResult(new AgentKernelDescriptor(
            "AgentKernel.Next",
            typeof(AgentKernel).Assembly.GetName().Version?.ToString(),
            DateTimeOffset.UtcNow,
            ModelCapabilities,
            diagnosticCapabilities,
            hostCapabilities,
            CreateHostFeatures(hostCapabilities),
            CapabilityPackHealth,
            capabilities,
            tools,
            metadata));
    }

    private AgentKernelDiagnosticCapabilities CreateDiagnosticCapabilities()
    {
        return new AgentKernelDiagnosticCapabilities(
            SupportsRunSummaries: SummaryReader is not null,
            SupportsRunSnapshots: SnapshotReader is not null,
            SupportsRunTimelines: TimelineReader is not null,
            SupportsApprovals: ApprovalStore is not null,
            SupportsArtifacts: ArtifactStore is not null,
            SupportsToolExecutionAudit: ToolExecutionAuditStore is not null,
            SupportsModelInvocationAudit: ModelInvocationAuditStore is not null,
            SupportsOrchestrationEvents: OrchestrationEventStore is not null,
            SupportsMemoryIngestion: MemoryIngestionPipeline is not null,
            SupportsMemoryAccessAudit: MemoryAccessAuditStore is not null,
            SupportsRunJobs: JobRunner is not null && JobScheduler is not null);
    }

    private AgentKernelHostCapabilities CreateHostCapabilities()
    {
        return new AgentKernelHostCapabilities(
            SupportsRun: Orchestrator is not null,
            SupportsRunPreflight: true,
            SupportsSafeRun: Orchestrator is not null,
            SupportsSafeStreamingRun: Orchestrator is not null,
            SupportsToolUsePreflight: true,
            SupportsHostTurnInput: HostAdapter is not null,
            SupportsEventStreaming: Orchestrator is not null,
            SupportsModelTokenStreaming: ModelCapabilities.SupportsStreaming,
            SupportsApprovalResume: ApprovalStore is not null,
            SupportsApprovalResumePreflight: ApprovalStore is not null,
            SupportsSafeApprovalResume: ApprovalStore is not null,
            SupportsSafeStreamingApprovalResume: ApprovalStore is not null,
            SupportsRunControl: RunControlStore is not null,
            SupportsRunControlPreflight: true,
            SupportsSafeRunControl: RunControlStore is not null,
            SupportsBackgroundJobs: JobRunner is not null && JobScheduler is not null,
            SupportsBackgroundJobSubmissionPreflight: true,
            SupportsBackgroundJobControlPreflight: true,
            SupportsSafeBackgroundJobSubmission: JobRunner is not null,
            SupportsSafeBackgroundJobControl: JobRunner is not null,
            SupportsSnapshots: SnapshotReader is not null,
            SupportsTimelines: TimelineReader is not null,
            SupportsArtifacts: ArtifactStore is not null,
            SupportsMemoryDocuments: VectorMemoryStore is not null,
            SupportsMemoryIngestion: MemoryIngestionPipeline is not null,
            SupportsToolExecutionAudit: ToolExecutionAuditStore is not null,
            SupportsModelInvocationAudit: ModelInvocationAuditStore is not null,
            SupportsOrchestrationEvents: OrchestrationEventStore is not null,
            SupportsHostAttachments: HostAdapter is not null,
            SupportsModelRequestPreflight: true);
    }

    private static IReadOnlyList<AgentKernelHostFeature> CreateHostFeatures(
        AgentKernelHostCapabilities capabilities)
    {
        return new[]
        {
            Feature(
                AgentKernelHostFeatureIds.RuntimeRun,
                "Agent run",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsRun,
                "Run an agent turn through the orchestrator.",
                SafeFeature(AgentKernelHostFeatureIds.RuntimeSafeRun)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeRunPreflight,
                "Agent run preflight",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsRunPreflight,
                "Check profile, tools, skills, and model readiness before starting an agent run."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeRun,
                "Safe agent run",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsSafeRun,
                "Preflight and start an agent run only when the request can be accepted.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeRun,
                    AgentKernelHostFeatureIds.RuntimeRunPreflight)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeStreamingRun,
                "Safe streaming agent run",
                AgentKernelHostFeatureCategories.Streaming,
                capabilities.SupportsSafeStreamingRun,
                "Preflight and start a streaming agent run only when the request can be accepted.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeEventStreaming,
                    AgentKernelHostFeatureIds.RuntimeRunPreflight)),
            Feature(
                AgentKernelHostFeatureIds.ToolUsePreflight,
                "Tool use preflight",
                AgentKernelHostFeatureCategories.Tool,
                capabilities.SupportsToolUsePreflight,
                "Check tool catalog, policy, argument validation, and risk before executing a tool call."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeHostTurnInput,
                "Host turn input",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsHostTurnInput,
                "Normalize host-native text and attachments into kernel messages."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeEventStreaming,
                "Event streaming",
                AgentKernelHostFeatureCategories.Streaming,
                capabilities.SupportsEventStreaming,
                "Publish run lifecycle events to a stream sink.",
                SafeFeature(AgentKernelHostFeatureIds.RuntimeSafeStreamingRun)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeModelTokenStreaming,
                "Model token streaming",
                AgentKernelHostFeatureCategories.Streaming,
                capabilities.SupportsModelTokenStreaming,
                "Use token-level streaming when the configured model client supports it."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeApprovalResume,
                "Approval resume",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsApprovalResume,
                "Resume a paused workflow from an approval decision.",
                SafeFeature(AgentKernelHostFeatureIds.RuntimeSafeApprovalResume)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight,
                "Approval resume preflight",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsApprovalResumePreflight,
                "Check whether a pending approval can be resumed before writing a resolution."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeApprovalResume,
                "Safe approval resume",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsSafeApprovalResume,
                "Preflight and resume an approval only when the request can be accepted.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeApprovalResume,
                    AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeStreamingApprovalResume,
                "Safe streaming approval resume",
                AgentKernelHostFeatureCategories.Streaming,
                capabilities.SupportsSafeStreamingApprovalResume,
                "Preflight and start streaming approval resume only when the request can be accepted.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeApprovalResume,
                    AgentKernelHostFeatureIds.RuntimeApprovalResumePreflight)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeRunControl,
                "Run control",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsRunControl,
                "Send cancellation or suspension signals to running threads.",
                SafeFeature(AgentKernelHostFeatureIds.RuntimeSafeRunControl)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeRunControlPreflight,
                "Run control preflight",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsRunControlPreflight,
                "Check whether a thread can accept a cancellation or suspension signal before writing it."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeRunControl,
                "Safe run control",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsSafeRunControl,
                "Preflight and write a run-control signal only when the target thread can accept it.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeRunControl,
                    AgentKernelHostFeatureIds.RuntimeRunControlPreflight)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeBackgroundJobs,
                "Background jobs",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsBackgroundJobs,
                "Submit, recover, dispatch, and schedule durable agent jobs.",
                SafeFeature(AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight,
                "Background job submission preflight",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsBackgroundJobSubmissionPreflight,
                "Check whether a run or approval-resume request can be submitted as a durable background job."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight,
                "Background job control preflight",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsBackgroundJobControlPreflight,
                "Check whether a durable background job can accept cancellation or suspension before requesting it."),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobSubmission,
                "Safe background job submission",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsSafeBackgroundJobSubmission,
                "Preflight and submit a durable background job only when the request can be accepted.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeBackgroundJobs,
                    AgentKernelHostFeatureIds.RuntimeBackgroundJobSubmissionPreflight)),
            Feature(
                AgentKernelHostFeatureIds.RuntimeSafeBackgroundJobControl,
                "Safe background job control",
                AgentKernelHostFeatureCategories.Runtime,
                capabilities.SupportsSafeBackgroundJobControl,
                "Preflight and request background job control only when the target job can accept it.",
                SafeActionMetadata(
                    AgentKernelHostFeatureIds.RuntimeBackgroundJobs,
                    AgentKernelHostFeatureIds.RuntimeBackgroundJobControlPreflight)),
            Feature(
                AgentKernelHostFeatureIds.ModelRequestPreflight,
                "Model request preflight",
                AgentKernelHostFeatureCategories.Model,
                capabilities.SupportsModelRequestPreflight,
                "Check whether the configured model client can accept a model request before invoking it."),
            Feature(
                AgentKernelHostFeatureIds.DiagnosticsSnapshots,
                "Snapshots",
                AgentKernelHostFeatureCategories.Diagnostics,
                capabilities.SupportsSnapshots,
                "Read an aggregated diagnostic snapshot for a thread."),
            Feature(
                AgentKernelHostFeatureIds.DiagnosticsTimelines,
                "Timelines",
                AgentKernelHostFeatureCategories.Diagnostics,
                capabilities.SupportsTimelines,
                "Read a replayable timeline for a thread."),
            Feature(
                AgentKernelHostFeatureIds.StorageArtifacts,
                "Artifacts",
                AgentKernelHostFeatureCategories.Storage,
                capabilities.SupportsArtifacts,
                "Store and query agent artifacts."),
            Feature(
                AgentKernelHostFeatureIds.MemoryDocuments,
                "Memory documents",
                AgentKernelHostFeatureCategories.Memory,
                capabilities.SupportsMemoryDocuments,
                "Read and delete documents in the configured vector memory store."),
            Feature(
                AgentKernelHostFeatureIds.MemoryIngestion,
                "Memory ingestion",
                AgentKernelHostFeatureCategories.Memory,
                capabilities.SupportsMemoryIngestion,
                "Ingest documents into configured memory stores."),
            Feature(
                AgentKernelHostFeatureIds.AuditToolExecution,
                "Tool execution audit",
                AgentKernelHostFeatureCategories.Audit,
                capabilities.SupportsToolExecutionAudit,
                "Query recorded tool execution attempts."),
            Feature(
                AgentKernelHostFeatureIds.AuditModelInvocation,
                "Model invocation audit",
                AgentKernelHostFeatureCategories.Audit,
                capabilities.SupportsModelInvocationAudit,
                "Query recorded model invocation attempts."),
            Feature(
                AgentKernelHostFeatureIds.AuditOrchestrationEvents,
                "Orchestration events",
                AgentKernelHostFeatureCategories.Audit,
                capabilities.SupportsOrchestrationEvents,
                "Query recorded orchestration events."),
            Feature(
                AgentKernelHostFeatureIds.InputHostAttachments,
                "Host attachments",
                AgentKernelHostFeatureCategories.Input,
                capabilities.SupportsHostAttachments,
                "Accept host-native attachments before message normalization.")
        };
    }

    private static AgentKernelHostFeature Feature(
        string featureId,
        string displayName,
        string category,
        bool isSupported,
        string description,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return new AgentKernelHostFeature(
            featureId,
            displayName,
            category,
            isSupported,
            description,
            isSupported ? null : "Required component is not configured.",
            metadata);
    }

    private static IReadOnlyDictionary<string, string> SafeFeature(string safeFeatureId)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [AgentKernelHostFeatureMetadataKeys.SafeFeatureId] = safeFeatureId
        };
    }

    private static IReadOnlyDictionary<string, string> SafeActionMetadata(
        string directFeatureId,
        string preflightFeatureId)
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [AgentKernelHostFeatureMetadataKeys.DirectFeatureId] = directFeatureId,
            [AgentKernelHostFeatureMetadataKeys.PreflightFeatureId] = preflightFeatureId
        };
    }

    private static AgentKernelHealthComponent RequiredComponent(
        string componentId,
        string displayName,
        object? component,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return component is null
            ? new AgentKernelHealthComponent(
                componentId,
                displayName,
                AgentKernelComponentHealthStatus.Error,
                Required: true,
                "必需组件未配置。",
                metadata)
            : new AgentKernelHealthComponent(
                componentId,
                displayName,
                AgentKernelComponentHealthStatus.Healthy,
                Required: true,
                "已配置。",
                metadata);
    }

    private static AgentKernelHealthComponent OptionalComponent(
        string componentId,
        string displayName,
        object? component,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        return component is null
            ? new AgentKernelHealthComponent(
                componentId,
                displayName,
                AgentKernelComponentHealthStatus.Disabled,
                Required: false,
                "可选组件未配置。",
                metadata)
            : new AgentKernelHealthComponent(
                componentId,
                displayName,
                AgentKernelComponentHealthStatus.Healthy,
                Required: false,
                "已配置。",
                metadata);
    }

    private static AgentKernelHealthStatus ResolveKernelHealthStatus(
        IReadOnlyList<AgentKernelHealthComponent> components,
        IReadOnlyList<CapabilityPackHealth> capabilityPackHealth)
    {
        if (components.Any(component => component.Status == AgentKernelComponentHealthStatus.Error) ||
            capabilityPackHealth.Any(pack => pack.Status == CapabilityPackHealthStatus.Error))
        {
            return AgentKernelHealthStatus.Error;
        }

        if (components.Any(component => component.Status == AgentKernelComponentHealthStatus.Warning) ||
            capabilityPackHealth.Any(pack => pack.Status == CapabilityPackHealthStatus.Warning))
        {
            return AgentKernelHealthStatus.Warning;
        }

        return AgentKernelHealthStatus.Healthy;
    }

}
