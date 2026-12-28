using AgentKernel.Next.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default composed Agent Kernel instance exposed to hosts.
/// </summary>
public sealed partial class AgentKernel : IAgentKernelHost, IAsyncDisposable
{
    private IAsyncDisposable? _ownedJobRunner;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    public AgentKernel(
        IAgentOrchestrator orchestrator,
        IAgentWorkflowRuntime runtime,
        IToolCatalog toolCatalog,
        IToolRiskExplainer toolRiskExplainer,
        IToolArgumentValidator toolArgumentValidator,
        IAgentProfileValidator agentProfileValidator,
        ICapabilityRegistry capabilityRegistry,
        ISkillRegistry skillRegistry,
        IAgentPolicyEvaluator policyEvaluator,
        IAgentHostAdapter hostAdapter,
        IApprovalStore approvalStore,
        IConversationStore conversationStore,
        IThreadStateStore threadStateStore,
        IVectorMemoryStore? vectorMemoryStore,
        IMemoryAccessPolicy memoryAccessPolicy,
        IMemoryAccessRecorder memoryAccessRecorder,
        IMemoryIngestionPipeline? memoryIngestionPipeline,
        IMemoryAccessAuditStore? memoryAccessAuditStore,
        IToolExecutionAuditStore? toolExecutionAuditStore,
        IAgentArtifactStore? artifactStore,
        IOrchestrationEventStore? orchestrationEventStore,
        IAgentRunControlStore runControlStore,
        IAgentPlanStore? planStore,
        IModelInvocationAuditStore? modelInvocationAuditStore,
        IAgentRunSummaryReader summaryReader,
        IAgentRunSnapshotReader snapshotReader,
        IAgentRunTimelineReader timelineReader,
        IAgentRunJobRunner? jobRunner,
        IAgentRunJobScheduler? jobScheduler,
        IReadOnlyList<CapabilityPackDefinition> capabilityPacks,
        IReadOnlyList<string> capabilityPackWarnings,
        IReadOnlyList<CapabilityPackDiagnostic>? capabilityPackDiagnostics = null,
        IReadOnlyList<CapabilityPackHealth>? capabilityPackHealth = null,
        ModelClientCapabilities? modelCapabilities = null)
    {
        Orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        Runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        ToolCatalog = toolCatalog ?? throw new ArgumentNullException(nameof(toolCatalog));
        ToolRiskExplainer = toolRiskExplainer ?? throw new ArgumentNullException(nameof(toolRiskExplainer));
        ToolArgumentValidator = toolArgumentValidator ?? throw new ArgumentNullException(nameof(toolArgumentValidator));
        AgentProfileValidator = agentProfileValidator ?? throw new ArgumentNullException(nameof(agentProfileValidator));
        CapabilityRegistry = capabilityRegistry ?? throw new ArgumentNullException(nameof(capabilityRegistry));
        SkillRegistry = skillRegistry ?? throw new ArgumentNullException(nameof(skillRegistry));
        PolicyEvaluator = policyEvaluator ?? throw new ArgumentNullException(nameof(policyEvaluator));
        HostAdapter = hostAdapter ?? throw new ArgumentNullException(nameof(hostAdapter));
        ApprovalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        ConversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        ThreadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        VectorMemoryStore = vectorMemoryStore;
        MemoryAccessPolicy = memoryAccessPolicy ?? throw new ArgumentNullException(nameof(memoryAccessPolicy));
        MemoryAccessRecorder = memoryAccessRecorder ?? throw new ArgumentNullException(nameof(memoryAccessRecorder));
        MemoryIngestionPipeline = memoryIngestionPipeline;
        MemoryAccessAuditStore = memoryAccessAuditStore;
        ToolExecutionAuditStore = toolExecutionAuditStore;
        ArtifactStore = artifactStore;
        OrchestrationEventStore = orchestrationEventStore;
        RunControlStore = runControlStore ?? throw new ArgumentNullException(nameof(runControlStore));
        PlanStore = planStore;
        ModelInvocationAuditStore = modelInvocationAuditStore;
        SummaryReader = summaryReader ?? throw new ArgumentNullException(nameof(summaryReader));
        SnapshotReader = snapshotReader ?? throw new ArgumentNullException(nameof(snapshotReader));
        TimelineReader = timelineReader ?? throw new ArgumentNullException(nameof(timelineReader));
        JobRunner = jobRunner;
        JobScheduler = jobScheduler;
        CapabilityPacks = capabilityPacks ?? throw new ArgumentNullException(nameof(capabilityPacks));
        CapabilityPackWarnings = capabilityPackWarnings ?? throw new ArgumentNullException(nameof(capabilityPackWarnings));
        CapabilityPackDiagnostics = capabilityPackDiagnostics ?? CreateDiagnosticsFromWarnings(capabilityPackWarnings);
        CapabilityPackHealth = capabilityPackHealth ?? CreateDefaultHealth(CapabilityPacks, CapabilityPackDiagnostics);
        ModelCapabilities = modelCapabilities ?? new ModelClientCapabilities("Unknown", "Unknown");
    }

    public IAgentOrchestrator Orchestrator { get; }

    public IAgentWorkflowRuntime Runtime { get; }

    public IToolCatalog ToolCatalog { get; }

    public IToolRiskExplainer ToolRiskExplainer { get; }

    public IToolArgumentValidator ToolArgumentValidator { get; }

    public IAgentProfileValidator AgentProfileValidator { get; }

    public ICapabilityRegistry CapabilityRegistry { get; }

    public ISkillRegistry SkillRegistry { get; }

    public IAgentPolicyEvaluator PolicyEvaluator { get; }

    public IAgentHostAdapter HostAdapter { get; }

    public IApprovalStore ApprovalStore { get; }

    public IConversationStore ConversationStore { get; }

    public IThreadStateStore ThreadStateStore { get; }

    public IVectorMemoryStore? VectorMemoryStore { get; }

    public IMemoryAccessPolicy MemoryAccessPolicy { get; }

    public IMemoryAccessRecorder MemoryAccessRecorder { get; }

    public IMemoryIngestionPipeline? MemoryIngestionPipeline { get; }

    public IMemoryAccessAuditStore? MemoryAccessAuditStore { get; }

    public IToolExecutionAuditStore? ToolExecutionAuditStore { get; }

    public IToolExecutionStateStore? ToolExecutionStateStore { get; internal set; }

    /// <summary>Optional long-lived execution identity store; independent of IAgentRuntimeStore.</summary>
    public IAgentExecutionStore? AgentExecutionStore { get; internal set; }

    internal IAgentRunJobStore? AgentExecutionJobStore { get; set; }

    internal IToolExecutionStateStore? AgentExecutionAuthorityToolStore { get; set; }

    internal AgentExecutionAdmissionCoordinator? ExecutionAdmissionCoordinator { get; set; }

    internal AgentExecutionBoundaryCoordinator? ExecutionBoundaryCoordinator { get; set; }

    public IAgentArtifactStore? ArtifactStore { get; }

    public IOrchestrationEventStore? OrchestrationEventStore { get; }

    public IAgentRunControlStore RunControlStore { get; }

    public IAgentPlanStore? PlanStore { get; }

    public IModelInvocationAuditStore? ModelInvocationAuditStore { get; }

    public IAgentRunSummaryReader SummaryReader { get; }

    public IAgentRunSnapshotReader SnapshotReader { get; }

    public IAgentRunTimelineReader TimelineReader { get; }

    public IAgentRunJobRunner? JobRunner { get; }

    public IAgentRunJobScheduler? JobScheduler { get; }

    public IReadOnlyList<CapabilityPackDefinition> CapabilityPacks { get; }

    public IReadOnlyList<string> CapabilityPackWarnings { get; }

    public IReadOnlyList<CapabilityPackDiagnostic> CapabilityPackDiagnostics { get; }

    public IReadOnlyList<CapabilityPackHealth> CapabilityPackHealth { get; }

    public ModelClientCapabilities ModelCapabilities { get; }

    internal void OwnJobRunner(IAsyncDisposable jobRunner)
    {
        _ownedJobRunner = jobRunner ?? throw new ArgumentNullException(nameof(jobRunner));
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null)
            {
                return new ValueTask(_disposeTask);
            }

            IAsyncDisposable? ownedJobRunner = _ownedJobRunner;
            _ownedJobRunner = null;
            _disposeTask = DisposeOwnedRuntimeAsync(BudgetDriver, ownedJobRunner);
            return new ValueTask(_disposeTask);
        }
    }

    private static async Task DisposeOwnedRuntimeAsync(ExecutionBudgetDriver? driver, IAsyncDisposable? runner)
    {
        if (driver is not null) await driver.DisposeAsync();
        if (runner is not null) await runner.DisposeAsync();
    }

    private static IReadOnlyList<CapabilityPackDiagnostic> CreateDiagnosticsFromWarnings(
        IReadOnlyList<string> warnings)
    {
        return warnings
            .Select(warning => new CapabilityPackDiagnostic(
                "pack.warning",
                warning,
                CapabilityPackDiagnosticSeverity.Warning))
            .ToArray();
    }

    private static IReadOnlyList<CapabilityPackHealth> CreateDefaultHealth(
        IReadOnlyList<CapabilityPackDefinition> packs,
        IReadOnlyList<CapabilityPackDiagnostic> diagnostics)
    {
        return packs
            .Select(pack =>
            {
                CapabilityPackDiagnostic[] packDiagnostics = diagnostics
                    .Where(diagnostic => string.Equals(diagnostic.PackId, pack.PackId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                return new CapabilityPackHealth(
                    pack.PackId,
                    pack.DisplayName,
                    pack.Version,
                    pack.IsEnabled,
                    pack.Capabilities.Count,
                    pack.Tools.Count,
                    ResolveHealthStatus(pack, packDiagnostics),
                    packDiagnostics);
            })
            .ToArray();
    }

    private static CapabilityPackHealthStatus ResolveHealthStatus(
        CapabilityPackDefinition pack,
        IReadOnlyList<CapabilityPackDiagnostic> diagnostics)
    {
        if (!pack.IsEnabled)
        {
            return CapabilityPackHealthStatus.Disabled;
        }

        if (diagnostics.Any(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Error))
        {
            return CapabilityPackHealthStatus.Error;
        }

        if (diagnostics.Any(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Warning))
        {
            return CapabilityPackHealthStatus.Warning;
        }

        return CapabilityPackHealthStatus.Healthy;
    }
}

public sealed partial class AgentKernelBuilder
{
    private readonly List<CapabilityPackDefinition> _capabilityPacks = new();
    private readonly List<IToolExecutionMiddleware> _toolExecutionMiddlewares = new();
    private readonly List<IAgentReasoningStrategy> _reasoningStrategies = new();
    private readonly Dictionary<string, IToolExecutor> _toolExecutorsByToolId = new(StringComparer.OrdinalIgnoreCase);

    private IConversationStore? _conversationStore;
    private IThreadStateStore? _threadStateStore;
    private IModelClient? _modelClient;
    private ISkillRegistry? _skillRegistry;
    private IToolCatalog? _toolCatalog;
    private IToolExecutor? _toolExecutor;
    private readonly List<ToolEffectSourceRegistration> _trustedToolEffectSources = [];
    private IApprovalStore? _approvalStore;
    private IExternalInputStore? _externalInputStore;
    private IMemoryContextPipeline? _memoryContextPipeline;
    private IContextProviderRegistry? _contextProviderRegistry;
    private IContextResolver? _contextResolver;
    private IContextCoordinator? _contextCoordinator;
    private IMemoryIngestionPipeline? _memoryIngestionPipeline;
    private IMemoryDocumentChunker? _memoryDocumentChunker;
    private IMemoryAccessPolicy? _memoryAccessPolicy;
    private IMemoryAccessRecorder? _memoryAccessRecorder;
    private IMemoryAccessAuditStore? _memoryAccessAuditStore;
    private IEmbeddingGenerator? _embeddingGenerator;
    private IVectorMemoryStore? _vectorMemoryStore;
    private IToolExecutionRecorder? _toolExecutionRecorder;
    private IToolExecutionStateStore? _toolExecutionStateStore;
    private IAgentExecutionStore? _agentExecutionStore;
    private IOrchestrationEventRecorder? _orchestrationEventRecorder;
    private IToolExecutionPipeline? _toolExecutionPipeline;
    private IToolRiskExplainer? _toolRiskExplainer;
    private IAgentProfileValidator? _agentProfileValidator;
    private IAgentPolicyEvaluator? _policyEvaluator;
    private ICapabilityRegistry? _capabilityRegistry;
    private ICapabilityPackLoader? _capabilityPackLoader;
    private IAgentHostAdapter? _hostAdapter;
    private IAgentRunControlStore? _runControlStore;
    private IAgentRunJobStore? _runJobStore;
    private IAgentRunJobRunner? _runJobRunner;
    private IAgentRunJobScheduler? _runJobScheduler;
    private AgentRunJobRetryPolicy? _runJobRetryPolicy;
    private AgentRunJobLeaseMaintenancePolicy? _runJobLeaseMaintenancePolicy;
    private IAgentPlanStore? _planStore;
    private IAgentPlanGenerator? _planGenerator;
    private IAgentPlanExecutor? _planExecutor;
    private IAgentRunSummaryReader? _summaryReader;
    private IAgentRunSnapshotReader? _snapshotReader;
    private IAgentRunTimelineReader? _timelineReader;
    private IOrchestrationEventStore? _orchestrationEventStore;
    private IToolExecutionAuditStore? _toolExecutionAuditStore;
    private IAgentArtifactStore? _artifactStore;
    private IModelInvocationRecorder? _modelInvocationRecorder;
    private IModelInvocationAuditStore? _modelInvocationAuditStore;
    private IModelInvocationExecutor? _modelInvocationExecutor;
    private ModelInvocationPolicy? _modelInvocationPolicy;
    private IModelResponseValidator? _modelResponseValidator;
    private IGoalContinuityContextProvider? _goalContinuityContextProvider;
    private IToolArgumentValidator? _toolArgumentValidator;
    private ITemplateRenderer? _templateRenderer;
    private IModelPromptComposer? _modelPromptComposer;
    private IAgentReasoningStrategy? _reasoningStrategy;
    private IAgentReasoningStrategyResolver? _reasoningStrategyResolver;
    private ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    public static AgentKernelBuilder Create()
    {
        return new AgentKernelBuilder();
    }

    public AgentKernelBuilder WithConversationStore(IConversationStore conversationStore)
    {
        _conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        return this;
    }

    public AgentKernelBuilder WithThreadStateStore(IThreadStateStore threadStateStore)
    {
        _threadStateStore = threadStateStore ?? throw new ArgumentNullException(nameof(threadStateStore));
        return this;
    }

    public AgentKernelBuilder WithRuntimeStore(IAgentRuntimeStore runtimeStore)
    {
        ArgumentNullException.ThrowIfNull(runtimeStore);

        _conversationStore = runtimeStore;
        _threadStateStore = runtimeStore;
        _approvalStore = runtimeStore;
        _toolExecutionAuditStore = runtimeStore;
        _toolExecutionRecorder = runtimeStore;
        if (runtimeStore is IToolExecutionStateStore toolExecutionStateStore)
        {
            _toolExecutionStateStore = toolExecutionStateStore;
        }
        if (runtimeStore is IAgentExecutionStore agentExecutionStore)
        {
            _agentExecutionStore = agentExecutionStore;
        }
        _orchestrationEventStore = runtimeStore;
        _orchestrationEventRecorder = runtimeStore;
        _artifactStore = runtimeStore;
        _runControlStore = runtimeStore;
        _runJobStore = runtimeStore;
        _planStore = runtimeStore;
        _memoryAccessAuditStore = runtimeStore;
        _memoryAccessRecorder = runtimeStore;
        _modelInvocationAuditStore = runtimeStore;
        _modelInvocationRecorder = runtimeStore;
        if (runtimeStore is IExternalInputStore externalInputStore)
        {
            _externalInputStore = externalInputStore;
        }

        return this;
    }

    public AgentKernelBuilder WithContextProviderRegistry(IContextProviderRegistry contextProviderRegistry)
    {
        _contextProviderRegistry = contextProviderRegistry
            ?? throw new ArgumentNullException(nameof(contextProviderRegistry));
        return this;
    }

    public AgentKernelBuilder WithContextResolver(IContextResolver contextResolver)
    {
        _contextResolver = contextResolver ?? throw new ArgumentNullException(nameof(contextResolver));
        return this;
    }

    public AgentKernelBuilder WithContextCoordinator(IContextCoordinator contextCoordinator)
    {
        _contextCoordinator = contextCoordinator ?? throw new ArgumentNullException(nameof(contextCoordinator));
        return this;
    }

    public AgentKernelBuilder WithExternalInputStore(IExternalInputStore externalInputStore)
    {
        _externalInputStore =
            externalInputStore ?? throw new ArgumentNullException(nameof(externalInputStore));
        return this;
    }

    public AgentKernelBuilder WithModelClient(IModelClient modelClient)
    {
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        return this;
    }

    public AgentKernelBuilder WithModelInvocationExecutor(IModelInvocationExecutor modelInvocationExecutor)
    {
        _modelInvocationExecutor = modelInvocationExecutor ?? throw new ArgumentNullException(nameof(modelInvocationExecutor));
        return this;
    }

    public AgentKernelBuilder WithModelInvocationPolicy(ModelInvocationPolicy modelInvocationPolicy)
    {
        _modelInvocationPolicy = modelInvocationPolicy ?? throw new ArgumentNullException(nameof(modelInvocationPolicy));
        return this;
    }

    /// <summary>
    /// Registers a write-only model invocation recorder.
    /// Use <see cref="WithModelInvocationAuditStore"/> when host code also needs query APIs.
    /// </summary>
    public AgentKernelBuilder WithModelInvocationRecorder(IModelInvocationRecorder modelInvocationRecorder)
    {
        _modelInvocationRecorder = modelInvocationRecorder ?? throw new ArgumentNullException(nameof(modelInvocationRecorder));
        if (modelInvocationRecorder is IModelInvocationAuditStore auditStore)
        {
            _modelInvocationAuditStore = auditStore;
        }

        return this;
    }

    /// <summary>
    /// Registers a queryable model invocation audit store and also uses it as the recorder.
    /// </summary>
    public AgentKernelBuilder WithModelInvocationAuditStore(IModelInvocationAuditStore modelInvocationAuditStore)
    {
        _modelInvocationAuditStore = modelInvocationAuditStore ?? throw new ArgumentNullException(nameof(modelInvocationAuditStore));
        _modelInvocationRecorder = modelInvocationAuditStore;
        return this;
    }

    public AgentKernelBuilder WithModelResponseValidator(IModelResponseValidator modelResponseValidator)
    {
        _modelResponseValidator = modelResponseValidator ?? throw new ArgumentNullException(nameof(modelResponseValidator));
        return this;
    }

    /// <summary>Registers a read-only exact-source adapter, not a model or outcome verifier.</summary>
    public AgentKernelBuilder WithGoalContinuityContextProvider(IGoalContinuityContextProvider provider)
    {
        _goalContinuityContextProvider = provider ?? throw new ArgumentNullException(nameof(provider));
        return this;
    }

    public AgentKernelBuilder WithSkillRegistry(ISkillRegistry skillRegistry)
    {
        _skillRegistry = skillRegistry ?? throw new ArgumentNullException(nameof(skillRegistry));
        return this;
    }

    public AgentKernelBuilder WithTemplateRenderer(ITemplateRenderer templateRenderer)
    {
        _templateRenderer = templateRenderer ?? throw new ArgumentNullException(nameof(templateRenderer));
        return this;
    }

    public AgentKernelBuilder WithModelPromptComposer(IModelPromptComposer modelPromptComposer)
    {
        _modelPromptComposer = modelPromptComposer ?? throw new ArgumentNullException(nameof(modelPromptComposer));
        return this;
    }

    public AgentKernelBuilder WithReasoningStrategy(IAgentReasoningStrategy reasoningStrategy)
    {
        _reasoningStrategy = reasoningStrategy ?? throw new ArgumentNullException(nameof(reasoningStrategy));
        return this;
    }

    public AgentKernelBuilder AddReasoningStrategy(IAgentReasoningStrategy reasoningStrategy)
    {
        _reasoningStrategies.Add(reasoningStrategy ?? throw new ArgumentNullException(nameof(reasoningStrategy)));
        return this;
    }

    public AgentKernelBuilder WithReasoningStrategyResolver(IAgentReasoningStrategyResolver reasoningStrategyResolver)
    {
        _reasoningStrategyResolver = reasoningStrategyResolver ?? throw new ArgumentNullException(nameof(reasoningStrategyResolver));
        return this;
    }

    public AgentKernelBuilder WithToolCatalog(IToolCatalog toolCatalog)
    {
        _toolCatalog = toolCatalog ?? throw new ArgumentNullException(nameof(toolCatalog));
        return this;
    }

    public AgentKernelBuilder WithToolExecutor(IToolExecutor toolExecutor)
    {
        _toolExecutor = toolExecutor ?? throw new ArgumentNullException(nameof(toolExecutor));
        return this;
    }

    /// <summary>
    /// Trust one concrete producer instance for exact ToolIds. Does not change routing
    /// or permissions: the existing route must actually invoke this wrapper.
    /// </summary>
    public AgentKernelBuilder AddTrustedToolEffectSource(TrustedToolEffectExecutor source, IEnumerable<string> toolIds)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(toolIds);
        HashSet<string> ids = new(toolIds, StringComparer.Ordinal);
        if (ids.Count == 0 || ids.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Exact ToolIds are required.", nameof(toolIds));
        if (_trustedToolEffectSources.Any(r => ReferenceEquals(r.Source, source) || r.Source.SourceId == source.SourceId))
            throw new InvalidOperationException("The effect source identity is already registered.");
        _trustedToolEffectSources.Add(new(source, ids));
        return this;
    }

    public AgentKernelBuilder WithToolArgumentValidator(IToolArgumentValidator toolArgumentValidator)
    {
        _toolArgumentValidator = toolArgumentValidator ?? throw new ArgumentNullException(nameof(toolArgumentValidator));
        return this;
    }

    public AgentKernelBuilder WithToolRiskExplainer(IToolRiskExplainer toolRiskExplainer)
    {
        _toolRiskExplainer = toolRiskExplainer ?? throw new ArgumentNullException(nameof(toolRiskExplainer));
        return this;
    }

    public AgentKernelBuilder WithAgentProfileValidator(IAgentProfileValidator agentProfileValidator)
    {
        _agentProfileValidator = agentProfileValidator ?? throw new ArgumentNullException(nameof(agentProfileValidator));
        return this;
    }

    public AgentKernelBuilder AddToolExecutor(string toolId, IToolExecutor toolExecutor)
    {
        if (string.IsNullOrWhiteSpace(toolId))
        {
            throw new ArgumentException("Tool id is required.", nameof(toolId));
        }

        ArgumentNullException.ThrowIfNull(toolExecutor);
        if (!_toolExecutorsByToolId.TryAdd(toolId, toolExecutor))
        {
            throw new InvalidOperationException($"A tool executor has already been registered for tool '{toolId}'.");
        }

        return this;
    }

    public AgentKernelBuilder AddToolExecutor(IEnumerable<string> toolIds, IToolExecutor toolExecutor)
    {
        ArgumentNullException.ThrowIfNull(toolIds);
        ArgumentNullException.ThrowIfNull(toolExecutor);

        foreach (string toolId in toolIds)
        {
            AddToolExecutor(toolId, toolExecutor);
        }

        return this;
    }

    public AgentKernelBuilder WithApprovalStore(IApprovalStore approvalStore)
    {
        _approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        return this;
    }

    public AgentKernelBuilder WithMemoryContextPipeline(IMemoryContextPipeline memoryContextPipeline)
    {
        _memoryContextPipeline = memoryContextPipeline ?? throw new ArgumentNullException(nameof(memoryContextPipeline));
        return this;
    }

    public AgentKernelBuilder WithMemoryIngestionPipeline(IMemoryIngestionPipeline memoryIngestionPipeline)
    {
        _memoryIngestionPipeline = memoryIngestionPipeline ?? throw new ArgumentNullException(nameof(memoryIngestionPipeline));
        return this;
    }

    public AgentKernelBuilder WithMemoryDocumentChunker(IMemoryDocumentChunker memoryDocumentChunker)
    {
        _memoryDocumentChunker = memoryDocumentChunker ?? throw new ArgumentNullException(nameof(memoryDocumentChunker));
        return this;
    }

    public AgentKernelBuilder WithMemoryAccessPolicy(IMemoryAccessPolicy memoryAccessPolicy)
    {
        _memoryAccessPolicy = memoryAccessPolicy ?? throw new ArgumentNullException(nameof(memoryAccessPolicy));
        return this;
    }

    /// <summary>
    /// Registers a write-only memory access recorder.
    /// Use <see cref="WithMemoryAccessAuditStore"/> when host code also needs query APIs.
    /// </summary>
    public AgentKernelBuilder WithMemoryAccessRecorder(IMemoryAccessRecorder memoryAccessRecorder)
    {
        _memoryAccessRecorder = memoryAccessRecorder ?? throw new ArgumentNullException(nameof(memoryAccessRecorder));
        if (memoryAccessRecorder is IMemoryAccessAuditStore auditStore)
        {
            _memoryAccessAuditStore = auditStore;
        }

        return this;
    }

    /// <summary>
    /// Registers a queryable memory access audit store and also uses it as the recorder.
    /// </summary>
    public AgentKernelBuilder WithMemoryAccessAuditStore(IMemoryAccessAuditStore memoryAccessAuditStore)
    {
        _memoryAccessAuditStore = memoryAccessAuditStore ?? throw new ArgumentNullException(nameof(memoryAccessAuditStore));
        _memoryAccessRecorder = memoryAccessAuditStore;
        return this;
    }

    public AgentKernelBuilder WithVectorMemory(
        IEmbeddingGenerator embeddingGenerator,
        IVectorMemoryStore vectorMemoryStore)
    {
        _embeddingGenerator = embeddingGenerator ?? throw new ArgumentNullException(nameof(embeddingGenerator));
        _vectorMemoryStore = vectorMemoryStore ?? throw new ArgumentNullException(nameof(vectorMemoryStore));
        return this;
    }

    /// <summary>
    /// Registers a write-only tool execution recorder.
    /// Use <see cref="WithToolExecutionAuditStore"/> when host code also needs query APIs.
    /// </summary>
    public AgentKernelBuilder WithToolExecutionRecorder(IToolExecutionRecorder toolExecutionRecorder)
    {
        _toolExecutionRecorder = toolExecutionRecorder ?? throw new ArgumentNullException(nameof(toolExecutionRecorder));
        if (toolExecutionRecorder is IToolExecutionAuditStore auditStore)
        {
            _toolExecutionAuditStore = auditStore;
        }

        return this;
    }

    /// <summary>
    /// Registers a write-only orchestration event recorder.
    /// Use <see cref="WithOrchestrationEventStore"/> when host code also needs query APIs.
    /// </summary>
    public AgentKernelBuilder WithOrchestrationEventRecorder(IOrchestrationEventRecorder orchestrationEventRecorder)
    {
        _orchestrationEventRecorder = orchestrationEventRecorder ?? throw new ArgumentNullException(nameof(orchestrationEventRecorder));
        if (orchestrationEventRecorder is IOrchestrationEventStore eventStore)
        {
            _orchestrationEventStore = eventStore;
        }

        return this;
    }

    /// <summary>
    /// Registers a queryable orchestration event store and also uses it as the recorder.
    /// </summary>
    public AgentKernelBuilder WithOrchestrationEventStore(IOrchestrationEventStore orchestrationEventStore)
    {
        _orchestrationEventStore = orchestrationEventStore ?? throw new ArgumentNullException(nameof(orchestrationEventStore));
        _orchestrationEventRecorder = orchestrationEventStore;
        return this;
    }

    /// <summary>
    /// Registers a queryable tool execution audit store and also uses it as the recorder.
    /// </summary>
    public AgentKernelBuilder WithToolExecutionAuditStore(IToolExecutionAuditStore toolExecutionAuditStore)
    {
        _toolExecutionAuditStore = toolExecutionAuditStore ?? throw new ArgumentNullException(nameof(toolExecutionAuditStore));
        _toolExecutionRecorder = toolExecutionAuditStore;
        return this;
    }

    /// <summary>
    /// Registers the authoritative current-state store for Kernel-managed Tool executions.
    /// This is distinct from the legacy best-effort audit projection.
    /// </summary>
    public AgentKernelBuilder WithToolExecutionStateStore(IToolExecutionStateStore toolExecutionStateStore)
    {
        _toolExecutionStateStore = toolExecutionStateStore
            ?? throw new ArgumentNullException(nameof(toolExecutionStateStore));
        return this;
    }

    public AgentKernelBuilder WithAgentExecutionStore(IAgentExecutionStore agentExecutionStore)
    {
        _agentExecutionStore = agentExecutionStore ?? throw new ArgumentNullException(nameof(agentExecutionStore));
        return this;
    }

    public AgentKernelBuilder WithArtifactStore(IAgentArtifactStore artifactStore)
    {
        _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        return this;
    }

    public AgentKernelBuilder WithToolExecutionPipeline(IToolExecutionPipeline toolExecutionPipeline)
    {
        _toolExecutionPipeline = toolExecutionPipeline ?? throw new ArgumentNullException(nameof(toolExecutionPipeline));
        return this;
    }

    public AgentKernelBuilder AddToolExecutionMiddleware(IToolExecutionMiddleware middleware)
    {
        _toolExecutionMiddlewares.Add(middleware ?? throw new ArgumentNullException(nameof(middleware)));
        return this;
    }

    public AgentKernelBuilder WithPolicyEvaluator(IAgentPolicyEvaluator policyEvaluator)
    {
        _policyEvaluator = policyEvaluator ?? throw new ArgumentNullException(nameof(policyEvaluator));
        return this;
    }

    public AgentKernelBuilder WithCapabilityRegistry(ICapabilityRegistry capabilityRegistry)
    {
        _capabilityRegistry = capabilityRegistry ?? throw new ArgumentNullException(nameof(capabilityRegistry));
        return this;
    }

    public AgentKernelBuilder AddCapabilityPack(CapabilityPackDefinition pack)
    {
        _capabilityPacks.Add(pack ?? throw new ArgumentNullException(nameof(pack)));
        return this;
    }

    public AgentKernelBuilder AddCapabilityPack(
        CapabilityPackDefinition pack,
        IToolExecutor toolExecutor)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(toolExecutor);

        AddCapabilityPack(pack);
        AddToolExecutor(pack.Tools.Select(tool => tool.ToolId), toolExecutor);
        return this;
    }

    public AgentKernelBuilder AddCapabilityPacks(IEnumerable<CapabilityPackDefinition> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        _capabilityPacks.AddRange(packs);
        return this;
    }

    public AgentKernelBuilder WithCapabilityPackLoader(ICapabilityPackLoader capabilityPackLoader)
    {
        _capabilityPackLoader = capabilityPackLoader ?? throw new ArgumentNullException(nameof(capabilityPackLoader));
        return this;
    }

    public AgentKernelBuilder WithHostAdapter(IAgentHostAdapter hostAdapter)
    {
        _hostAdapter = hostAdapter ?? throw new ArgumentNullException(nameof(hostAdapter));
        return this;
    }

    public AgentKernelBuilder WithRunControlStore(IAgentRunControlStore runControlStore)
    {
        _runControlStore = runControlStore ?? throw new ArgumentNullException(nameof(runControlStore));
        return this;
    }

    public AgentKernelBuilder WithRunJobStore(IAgentRunJobStore runJobStore)
    {
        _runJobStore = runJobStore ?? throw new ArgumentNullException(nameof(runJobStore));
        return this;
    }

    public AgentKernelBuilder WithPlanStore(IAgentPlanStore planStore)
    {
        _planStore = planStore ?? throw new ArgumentNullException(nameof(planStore));
        return this;
    }

    public AgentKernelBuilder WithPlanGenerator(IAgentPlanGenerator planGenerator)
    {
        _planGenerator = planGenerator ?? throw new ArgumentNullException(nameof(planGenerator));
        return this;
    }

    public AgentKernelBuilder WithPlanExecutor(IAgentPlanExecutor planExecutor)
    {
        _planExecutor = planExecutor ?? throw new ArgumentNullException(nameof(planExecutor));
        return this;
    }

    public AgentKernelBuilder WithRunJobRunner(IAgentRunJobRunner runJobRunner)
    {
        _runJobRunner = runJobRunner ?? throw new ArgumentNullException(nameof(runJobRunner));
        return this;
    }

    public AgentKernelBuilder WithRunJobScheduler(IAgentRunJobScheduler runJobScheduler)
    {
        _runJobScheduler = runJobScheduler ?? throw new ArgumentNullException(nameof(runJobScheduler));
        return this;
    }

    public AgentKernelBuilder WithRunJobRetryPolicy(AgentRunJobRetryPolicy retryPolicy)
    {
        _runJobRetryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        return this;
    }

    public AgentKernelBuilder WithRunJobLeaseMaintenancePolicy(
        AgentRunJobLeaseMaintenancePolicy leaseMaintenancePolicy)
    {
        _runJobLeaseMaintenancePolicy = leaseMaintenancePolicy ??
            throw new ArgumentNullException(nameof(leaseMaintenancePolicy));
        return this;
    }

    public AgentKernelBuilder WithSummaryReader(IAgentRunSummaryReader summaryReader)
    {
        _summaryReader = summaryReader ?? throw new ArgumentNullException(nameof(summaryReader));
        return this;
    }

    public AgentKernelBuilder WithSnapshotReader(IAgentRunSnapshotReader snapshotReader)
    {
        _snapshotReader = snapshotReader ?? throw new ArgumentNullException(nameof(snapshotReader));
        return this;
    }

    public AgentKernelBuilder WithTimelineReader(IAgentRunTimelineReader timelineReader)
    {
        _timelineReader = timelineReader ?? throw new ArgumentNullException(nameof(timelineReader));
        return this;
    }

    public AgentKernelBuilder WithLoggerFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        return this;
    }

    public async Task<AgentKernel> BuildAsync(CancellationToken cancellationToken = default)
    {
        IConversationStore conversationStore = Require(_conversationStore, nameof(_conversationStore));
        IThreadStateStore threadStateStore = Require(_threadStateStore, nameof(_threadStateStore));
        IModelClient modelClient = Require(_modelClient, nameof(_modelClient));
        IToolExecutor toolExecutor = BuildToolExecutor();
        IApprovalStore approvalStore = Require(_approvalStore, nameof(_approvalStore));

        ICapabilityPackLoader packLoader =
            _capabilityPackLoader ?? new StaticCapabilityPackLoader(_capabilityPacks);
        CapabilityPackLoadResult packLoadResult = await packLoader.LoadAsync(cancellationToken);
        IReadOnlyList<CapabilityPackDiagnostic> capabilityPackDiagnostics =
            CreateCapabilityPackDiagnostics(packLoadResult.Packs, packLoadResult);
        IReadOnlyList<string> capabilityPackWarnings = CreateCapabilityPackWarnings(capabilityPackDiagnostics);
        IReadOnlyList<CapabilityPackHealth> capabilityPackHealth =
            CreateCapabilityPackHealth(
                packLoadResult.Packs,
                packLoadResult.DisabledPacks ?? Array.Empty<CapabilityPackDefinition>(),
                capabilityPackDiagnostics);

        ISkillRegistry skillRegistry = _skillRegistry ?? new EmptySkillRegistry();
        IToolCatalog toolCatalog = _toolCatalog ?? StaticToolCatalog.FromCapabilityPacks(packLoadResult.Packs);
        if ((_externalInputStore is not null || _agentExecutionStore is IAgentExecutionExternalInputStore) &&
            toolCatalog.TryGetDefinition(ExternalInputControlTool.ToolId, out _))
        {
            throw new InvalidOperationException(
                $"Tool id '{ExternalInputControlTool.ToolId}' is reserved by AgentKernel.Next.");
        }

        IToolRiskExplainer toolRiskExplainer = _toolRiskExplainer ?? DefaultToolRiskExplainer.Instance;
        IAgentProfileValidator agentProfileValidator =
            _agentProfileValidator ?? DefaultAgentProfileValidator.Instance;
        ICapabilityRegistry capabilityRegistry =
            _capabilityRegistry ?? StaticCapabilityRegistry.FromCapabilityPacks(packLoadResult.Packs);
        IAgentPolicyEvaluator policyEvaluator = _policyEvaluator ?? new DefaultAgentPolicyEvaluator();
        IAgentHostAdapter hostAdapter = _hostAdapter ?? DefaultAgentHostAdapter.Instance;
        IMemoryAccessPolicy memoryAccessPolicy = _memoryAccessPolicy ?? new DefaultMemoryAccessPolicy();
        IMemoryAccessRecorder memoryAccessRecorder =
            _memoryAccessRecorder ?? NullMemoryAccessRecorder.Instance;
        IModelInvocationRecorder modelInvocationRecorder =
            _modelInvocationRecorder ?? NullModelInvocationRecorder.Instance;
        IAgentRunControlStore runControlStore = _runControlStore ?? NullAgentRunControlStore.Instance;
        IModelInvocationExecutor modelInvocationExecutor =
            _modelInvocationExecutor
            ?? new DefaultModelInvocationExecutor(
                _modelInvocationPolicy,
                _loggerFactory.CreateLogger<DefaultModelInvocationExecutor>(),
                modelInvocationRecorder);
        IModelResponseValidator modelResponseValidator =
            _modelResponseValidator ?? new DefaultModelResponseValidator();
        IToolArgumentValidator toolArgumentValidator =
            _toolArgumentValidator ?? DefaultToolArgumentValidator.Instance;
        IToolExecutionRecorder toolExecutionRecorder =
            _toolExecutionRecorder ?? NullToolExecutionRecorder.Instance;
        IOrchestrationEventRecorder orchestrationEventRecorder =
            _orchestrationEventRecorder ?? NullOrchestrationEventRecorder.Instance;
        IAgentRunSummaryReader summaryReader = _summaryReader ?? new DefaultAgentRunSummaryReader(
            threadStateStore,
            runControlStore);
        IAgentRunSnapshotReader snapshotReader = _snapshotReader ?? new DefaultAgentRunSnapshotReader(
            threadStateStore,
            conversationStore,
            _orchestrationEventStore,
            _toolExecutionAuditStore,
            _artifactStore,
            _modelInvocationAuditStore,
            runControlStore,
            _planStore);
        IAgentRunTimelineReader timelineReader = _timelineReader ?? new DefaultAgentRunTimelineReader(
            threadStateStore,
            conversationStore,
            _orchestrationEventStore,
            _toolExecutionAuditStore,
            _modelInvocationAuditStore,
            _artifactStore,
            runControlStore,
            _planStore);

        IToolExecutionStateStore toolExecutionStateStore =
            _toolExecutionStateStore ?? new InProcessToolExecutionStateStore();
        AuthorityDerivedToolCallProtocolCompletionComposer protocolCompletionComposer = new(
            approvalStore,
            toolExecutionStateStore,
            _loggerFactory.CreateLogger<AuthorityDerivedToolCallProtocolCompletionComposer>());
        IMemoryContextPipeline memoryContextPipeline =
            _memoryContextPipeline
            ?? new DefaultMemoryContextPipeline(
                conversationStore,
                _embeddingGenerator,
                _vectorMemoryStore,
                memoryAccessPolicy,
                memoryAccessRecorder,
                protocolCompletionComposer,
                _loggerFactory.CreateLogger<DefaultMemoryContextPipeline>());
        IContextResolver contextResolver = _contextResolver ?? new DefaultContextResolver();
        IContextCoordinator contextCoordinator =
            _contextCoordinator
            ?? new DefaultContextCoordinator(
                _contextProviderRegistry
                ?? new ContextProviderRegistry(Array.Empty<IContextProvider>()),
                contextResolver);
        IMemoryIngestionPipeline? memoryIngestionPipeline = _memoryIngestionPipeline;
        if (memoryIngestionPipeline is null &&
            _embeddingGenerator is not null &&
            _vectorMemoryStore is not null)
        {
            memoryIngestionPipeline = new DefaultMemoryIngestionPipeline(
                _embeddingGenerator,
                _vectorMemoryStore,
                _memoryDocumentChunker,
                memoryAccessPolicy,
                memoryAccessRecorder,
                _loggerFactory.CreateLogger<DefaultMemoryIngestionPipeline>());
        }

        IToolExecutionPipeline? toolExecutionPipeline = _toolExecutionPipeline;
        if (toolExecutionPipeline is null && _toolExecutionMiddlewares.Count > 0)
        {
            toolExecutionPipeline = new DefaultToolExecutionPipeline(
                toolExecutor,
                CreateDefaultToolExecutionMiddlewares(
                    toolArgumentValidator,
                    _toolExecutionMiddlewares));
        }

        IAgentReasoningStrategyResolver reasoningStrategyResolver =
            _reasoningStrategyResolver
            ?? AgentReasoningStrategyRegistry.CreateDefault(
                _reasoningStrategy,
                _reasoningStrategies,
                CreatePlanAndExecuteStrategy());
        DefaultAgentWorkflowRuntime runtime = _externalInputStore is null
            ? new DefaultAgentWorkflowRuntime(
                conversationStore,
                threadStateStore,
                modelClient,
                skillRegistry,
                toolCatalog,
                toolExecutor,
                approvalStore,
                memoryContextPipeline,
                _loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
                toolExecutionStateStore,
                toolExecutionRecorder,
                orchestrationEventRecorder,
                toolExecutionPipeline,
                policyEvaluator,
                runControlStore,
                modelInvocationExecutor,
                modelResponseValidator,
                toolArgumentValidator,
                toolRiskExplainer,
                _templateRenderer,
                _modelPromptComposer,
                _planStore,
                _reasoningStrategy,
                reasoningStrategyResolver)
            : new DefaultAgentWorkflowRuntime(
                conversationStore,
                threadStateStore,
                modelClient,
                skillRegistry,
                toolCatalog,
                toolExecutor,
                approvalStore,
                memoryContextPipeline,
                _externalInputStore,
                _loggerFactory.CreateLogger<DefaultAgentWorkflowRuntime>(),
                toolExecutionStateStore,
                toolExecutionRecorder,
                orchestrationEventRecorder,
                toolExecutionPipeline,
                policyEvaluator,
                runControlStore,
                modelInvocationExecutor,
                modelResponseValidator,
                toolArgumentValidator,
                toolRiskExplainer,
                _templateRenderer,
                _modelPromptComposer,
                _planStore,
                _reasoningStrategy,
                reasoningStrategyResolver);
        runtime.ConfigureContextCoordinator(contextCoordinator, contextResolver);
        runtime.ConfigureGoalContinuity(_goalContinuityContextProvider);
        runtime.ConfigureToolEffectSources(_trustedToolEffectSources.ToArray());

        bool verificationJointAuthorityAvailable = _agentExecutionStore is IAgentExecutionVerificationFeedbackStore jointVerification &&
            ReferenceEquals(jointVerification, _runJobStore) && ReferenceEquals(jointVerification, _toolExecutionStateStore) &&
            ReferenceEquals(jointVerification, approvalStore) && ReferenceEquals(jointVerification, threadStateStore);
        bool evaluationAdviceConfigured = verificationJointAuthorityAvailable &&
            _agentExecutionStore is IExecutionEvaluationAdviceStore &&
            _evaluationAdviceInputs is not null && _evaluationAdviceAuthorization is not null &&
            _evaluationAdviceTransport is not null && _executionBudgetRuntimeBinding is not null &&
            (modelClient is IControlledSingleSubmissionModelClient || _evaluationAdviceTestModel is not null);
        ExecutionBudgetAuthority? budgetAuthority = _agentExecutionStore is IAgentExecutionIterationBudgetStore budgetStore &&
            _runJobStore is not null && _toolExecutionStateStore is not null
            ? new ExecutionBudgetAuthority(budgetStore, _runJobStore, _toolExecutionStateStore,
                _goalContinuityContextProvider, _executionContinuationAuthorizationProvider, modelClient,
                _executionBudgetRuntimeBinding, _executionBudgetStorageReadiness,
                _executionOutcomeVerificationProvider, _executionVerifiedOutcomeHost, verificationJointAuthorityAvailable,
                evaluationAdviceConfigured)
            : null;
        runtime.ConfigureExecutionBudgetAuthority(budgetAuthority);

        AgentExecutionAdmissionCoordinator? executionAdmissionCoordinator =
            _agentExecutionStore is IAgentExecutionAdmissionStore admissionStore
                ? new AgentExecutionAdmissionCoordinator(
                    admissionStore,
                    threadStateStore,
                    _runJobStore,
                    approvalStore,
                    toolExecutionStateStore)
                : null;
        runtime.ConfigureExecutionAdmissionCoordinator(executionAdmissionCoordinator);
        executionAdmissionCoordinator?.ConfigureExecutionBudgetAuthority(budgetAuthority);
        runtime.ConfigureExecutionBoundaryStore(_agentExecutionStore as IAgentExecutionBoundaryStore);

        DefaultAgentOrchestrator orchestrator = new(
            runtime,
            _loggerFactory.CreateLogger<DefaultAgentOrchestrator>());
        IAgentRunJobRunner? runJobRunner = _runJobRunner;
        bool ownsRunJobRunner = false;
        if (runJobRunner is null && _runJobStore is not null)
        {
            runJobRunner = new DefaultAgentRunJobRunner(
                orchestrator,
                _runJobStore,
                runControlStore,
                _loggerFactory.CreateLogger<DefaultAgentRunJobRunner>(),
                ownerId: null,
                _runJobRetryPolicy,
                orchestrationEventRecorder,
                _runJobLeaseMaintenancePolicy ?? AgentRunJobLeaseMaintenancePolicy.CreateDefault(),
                TimeProvider.System);
            ownsRunJobRunner = true;
        }
        if (runJobRunner is DefaultAgentRunJobRunner defaultRunJobRunner)
        {
            defaultRunJobRunner.ConfigureExecutionAdmissionCoordinator(
                executionAdmissionCoordinator);
            defaultRunJobRunner.ConfigureToolExecutionStore(toolExecutionStateStore);
        }
        IAgentRunJobScheduler? runJobScheduler = _runJobScheduler;
        if (runJobScheduler is null && runJobRunner is not null)
        {
            runJobScheduler = new DefaultAgentRunJobScheduler(
                runJobRunner,
                _loggerFactory.CreateLogger<DefaultAgentRunJobScheduler>());
        }

        AgentKernel kernel = new(
            orchestrator,
            runtime,
            toolCatalog,
            toolRiskExplainer,
            toolArgumentValidator,
            agentProfileValidator,
            capabilityRegistry,
            skillRegistry,
            policyEvaluator,
            hostAdapter,
            approvalStore,
            conversationStore,
            threadStateStore,
            _vectorMemoryStore,
            memoryAccessPolicy,
            memoryAccessRecorder,
            memoryIngestionPipeline,
            _memoryAccessAuditStore,
            _toolExecutionAuditStore,
            _artifactStore,
            _orchestrationEventStore,
            runControlStore,
            _planStore,
            _modelInvocationAuditStore,
            summaryReader,
            snapshotReader,
            timelineReader,
            runJobRunner,
            runJobScheduler,
            packLoadResult.Packs,
            capabilityPackWarnings,
            capabilityPackDiagnostics,
            capabilityPackHealth,
            GetModelCapabilities(modelClient));
        kernel.ToolExecutionStateStore = toolExecutionStateStore;
        kernel.DecisionCoordinator = _agentDecisionStore is not null && _agentDecisionPolicy is not null
            ? new AgentDecisionCoordinator(modelClient, modelInvocationExecutor,
                _modelPromptComposer ?? DefaultModelPromptComposer.Instance, toolArgumentValidator,
                _agentDecisionStore, _agentDecisionPolicy, _decisionValidationProfile, _decisionCandidateValidator)
            : null;
        kernel.AgentExecutionStore = _agentExecutionStore;
        kernel.AgentExecutionJobStore = _runJobStore;
        kernel.AgentExecutionAuthorityToolStore = _toolExecutionStateStore;
        kernel.ExecutionAdmissionCoordinator = executionAdmissionCoordinator;
        bool managedInputAvailable = _agentExecutionStore is IAgentExecutionExternalInputStore jointInput &&
            ReferenceEquals(jointInput, _runJobStore) && ReferenceEquals(jointInput, _toolExecutionStateStore) &&
            ReferenceEquals(jointInput, conversationStore) && ReferenceEquals(jointInput, threadStateStore) &&
            ReferenceEquals(jointInput, approvalStore) && runJobRunner is IManagedExternalInputJobRunner;
        kernel.ExecutionBoundaryCoordinator = _agentExecutionStore is IAgentExecutionBoundaryStore boundaryStore
            ? new AgentExecutionBoundaryCoordinator(boundaryStore, threadStateStore, _runJobStore,
                approvalStore, _toolExecutionStateStore, _externalInputStore, runControlStore)
            : null;
        kernel.ExecutionContinuationCoordinator = _agentExecutionStore is IAgentExecutionContinuationStore continuationStore &&
            kernel.ExecutionBoundaryCoordinator is not null && executionAdmissionCoordinator is not null &&
            _runJobStore is not null && runJobRunner is DefaultAgentRunJobRunner
            ? new AgentExecutionContinuationCoordinator(continuationStore, kernel.ExecutionBoundaryCoordinator,
                executionAdmissionCoordinator, _runJobStore, runJobRunner, approvalStore, _toolExecutionStateStore, budgetAuthority, managedInputAvailable)
            : null;
        kernel.ExecutionStartCoordinator = _agentExecutionStore is IAgentExecutionStartStore startStore &&
            executionAdmissionCoordinator is not null && _runJobStore is not null && runJobRunner is DefaultAgentRunJobRunner
            ? new AgentExecutionStartCoordinator(startStore, executionAdmissionCoordinator, _runJobStore, runJobRunner, _toolExecutionStateStore, budgetAuthority, managedInputAvailable)
            : null;
        kernel.DriveObservation = _agentExecutionStore is null ? null :
            new ExecutionDriveObservation(_agentExecutionStore, _runJobStore, _toolExecutionStateStore);
        if (_agentExecutionStore is IAgentExecutionIterationBudgetStore optedInStore && budgetAuthority is not null &&
            kernel.ExecutionContinuationCoordinator is not null && kernel.ExecutionBoundaryCoordinator is not null &&
            _runJobStore is not null && _toolExecutionStateStore is not null && runJobRunner is DefaultAgentRunJobRunner budgetRunner)
        {
            kernel.BudgetCoordinator = new ExecutionBudgetCoordinator(optedInStore, kernel.ExecutionContinuationCoordinator,
                kernel.ExecutionBoundaryCoordinator, _runJobStore, approvalStore, _toolExecutionStateStore);
            if (verificationJointAuthorityAvailable && _executionOutcomeVerificationProvider is not null &&
                _executionVerifiedOutcomeHost is not null)
                kernel.VerificationCoordinator = new ExecutionVerificationCoordinator(optedInStore,
                    kernel.ExecutionContinuationCoordinator, kernel.ExecutionBoundaryCoordinator, budgetAuthority,
                    _runJobStore, approvalStore, _toolExecutionStateStore, _executionOutcomeVerificationProvider,
                    _executionVerifiedOutcomeHost, kernel.TerminalizeAgentExecutionAsync,
                    kernel.DiagnoseAgentExecutionTerminalizationAsync,
                    evaluationAdviceConfigured ? new ExecutionEvaluationAdviceProducer(
                        (IExecutionEvaluationAdviceStore)_agentExecutionStore!,
                        _evaluationAdviceInputs!, _evaluationAdviceAuthorization!,
                        _evaluationAdviceTestModel ?? new ExecutionEvaluationAdviceModel(modelClient,
                            _evaluationAdviceTransport!, _executionBudgetRuntimeBinding!, _modelInvocationRecorder)) : null);
            kernel.BudgetDriver = new ExecutionBudgetDriver(optedInStore, budgetAuthority, kernel.BudgetCoordinator,
                kernel.VerificationCoordinator);
            budgetRunner.ConfigureExecutionBudgetCompletion(kernel.BudgetDriver.WakeAsync);
        }
        if (runJobRunner is DefaultAgentRunJobRunner managedRunner)
            managedRunner.ConfigureExecutionBoundaryCoordinator(kernel.ExecutionBoundaryCoordinator);
        if (ownsRunJobRunner && runJobRunner is IAsyncDisposable ownedJobRunner)
        {
            kernel.OwnJobRunner(ownedJobRunner);
        }

        return kernel;
    }

    private static ModelClientCapabilities GetModelCapabilities(IModelClient modelClient)
    {
        return modelClient is IModelClientCapabilityProvider capabilityProvider
            ? capabilityProvider.Capabilities
            : new ModelClientCapabilities(modelClient.GetType().Name, modelClient.GetType().Name);
    }

    private IAgentReasoningStrategy? CreatePlanAndExecuteStrategy()
    {
        return _planGenerator is null && _planExecutor is null
            ? null
            : new PlanAndExecuteReasoningStrategy(_planGenerator, _planExecutor);
    }

    private static IReadOnlyList<IToolExecutionMiddleware> CreateDefaultToolExecutionMiddlewares(
        IToolArgumentValidator toolArgumentValidator,
        IReadOnlyList<IToolExecutionMiddleware> additionalMiddlewares)
    {
        List<IToolExecutionMiddleware> middlewares = new()
        {
            new ToolExecutionResultNormalizationMiddleware(),
            new ToolExecutionExceptionMiddleware(),
            new ToolExecutionTimeoutMiddleware(),
            new ToolArgumentValidationMiddleware(toolArgumentValidator)
        };

        middlewares.AddRange(additionalMiddlewares);
        return middlewares;
    }

    private IToolExecutor BuildToolExecutor()
    {
        if (_toolExecutorsByToolId.Count == 0)
        {
            return Require(_toolExecutor, nameof(_toolExecutor));
        }

        return new ToolExecutorRouter(_toolExecutorsByToolId, _toolExecutor);
    }

    private IReadOnlyList<CapabilityPackDiagnostic> CreateCapabilityPackDiagnostics(
        IReadOnlyList<CapabilityPackDefinition> packs,
        CapabilityPackLoadResult packLoadResult)
    {
        List<CapabilityPackDiagnostic> diagnostics = new(
            packLoadResult.Diagnostics ?? packLoadResult.Warnings.Select(warning => new CapabilityPackDiagnostic(
                "pack.warning",
                warning,
                CapabilityPackDiagnosticSeverity.Warning)));

        if (_toolExecutionPipeline is not null ||
            _toolExecutor is not null ||
            _toolExecutorsByToolId.Count == 0)
        {
            return diagnostics;
        }

        foreach (CapabilityPackDefinition pack in packs)
        {
            foreach (ToolDefinition tool in pack.Tools)
            {
                if (!_toolExecutorsByToolId.ContainsKey(tool.ToolId))
                {
                    diagnostics.Add(new CapabilityPackDiagnostic(
                        "tool.executor.missing",
                        $"Tool '{tool.ToolId}' was loaded but no tool executor route was registered. Calls to this tool will return Unsupported.",
                        CapabilityPackDiagnosticSeverity.Warning,
                        PackId: pack.PackId,
                        CapabilityId: tool.CapabilityId,
                        ToolId: tool.ToolId));
                }
            }
        }

        // Only inspect the built-in static catalog. Custom catalogs may resolve per request.
        if (_toolCatalog is StaticToolCatalog catalog)
        {
            foreach (ToolDefinition tool in catalog.Definitions)
            {
                if (!_toolExecutorsByToolId.ContainsKey(tool.ToolId) &&
                    !diagnostics.Any(d => d.Code == "tool.executor.missing" &&
                        string.Equals(d.ToolId, tool.ToolId, StringComparison.OrdinalIgnoreCase)))
                {
                    diagnostics.Add(new CapabilityPackDiagnostic(
                        "tool.executor.missing",
                        $"Static tool '{tool.ToolId}' has no tool executor route. Call AddToolExecutor with the same ID.",
                        CapabilityPackDiagnosticSeverity.Warning,
                        CapabilityId: tool.CapabilityId,
                        ToolId: tool.ToolId));
                }
            }
        }

        if (_toolCatalog is StaticToolCatalog || (_toolCatalog is null && packs.Count == 0))
        {
            foreach (string id in _toolExecutorsByToolId.Keys)
            {
                if (_toolCatalog is null || !_toolCatalog.TryGetDefinition(id, out _))
                {
                    diagnostics.Add(new CapabilityPackDiagnostic(
                        "tool.definition.missing",
                        $"Executor '{id}' is not in the tool catalog. Register its definition to expose it to the model.",
                        CapabilityPackDiagnosticSeverity.Warning,
                        ToolId: id));
                }
            }
        }
        return diagnostics;
    }

    private static IReadOnlyList<string> CreateCapabilityPackWarnings(
        IReadOnlyList<CapabilityPackDiagnostic> diagnostics)
    {
        return diagnostics
            .Where(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Warning)
            .Select(diagnostic => diagnostic.Message)
            .ToArray();
    }

    private static IReadOnlyList<CapabilityPackHealth> CreateCapabilityPackHealth(
        IReadOnlyList<CapabilityPackDefinition> enabledPacks,
        IReadOnlyList<CapabilityPackDefinition> disabledPacks,
        IReadOnlyList<CapabilityPackDiagnostic> diagnostics)
    {
        return enabledPacks
            .Concat(disabledPacks)
            .Select(pack =>
            {
                CapabilityPackDiagnostic[] packDiagnostics = diagnostics
                    .Where(diagnostic => string.Equals(diagnostic.PackId, pack.PackId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                CapabilityPackHealthStatus status;
                if (!pack.IsEnabled)
                {
                    status = CapabilityPackHealthStatus.Disabled;
                }
                else if (packDiagnostics.Any(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Error))
                {
                    status = CapabilityPackHealthStatus.Error;
                }
                else if (packDiagnostics.Any(diagnostic => diagnostic.Severity == CapabilityPackDiagnosticSeverity.Warning))
                {
                    status = CapabilityPackHealthStatus.Warning;
                }
                else
                {
                    status = CapabilityPackHealthStatus.Healthy;
                }

                return new CapabilityPackHealth(
                    pack.PackId,
                    pack.DisplayName,
                    pack.Version,
                    pack.IsEnabled,
                    pack.Capabilities.Count,
                    pack.Tools.Count,
                    status,
                    packDiagnostics);
            })
            .ToArray();
    }

    private static T Require<T>(T? value, string fieldName)
        where T : class
    {
        if (value is null)
        {
            string setup = fieldName switch
            {
                nameof(_conversationStore) => "Call WithRuntimeStore or WithConversationStore.",
                nameof(_threadStateStore) => "Call WithRuntimeStore or WithThreadStateStore.",
                nameof(_approvalStore) => "Call WithRuntimeStore or WithApprovalStore.",
                nameof(_modelClient) => "Call WithModelClient with an IModelClient.",
                nameof(_toolExecutor) => "Call AddToolExecutor or WithToolExecutor. For chat only, pass an empty ToolExecutorRouter.",
                _ => "Check your builder configuration."
            };
            throw new InvalidOperationException(
                $"AgentKernelBuilder cannot build because '{fieldName}' was not configured. {setup}");
        }

        return value;
    }
}
