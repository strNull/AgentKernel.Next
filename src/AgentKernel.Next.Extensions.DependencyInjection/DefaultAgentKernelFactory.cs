using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Kernel = AgentKernel.Next.Core.AgentKernel;

namespace AgentKernel.Next.Extensions.DependencyInjection;

internal sealed class DefaultAgentKernelFactory : IAgentKernelFactory
{
    private readonly AgentKernelBuilderConfiguration _configuration;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IServiceProvider _services;
    private Kernel? _kernel;

    public DefaultAgentKernelFactory(
        IServiceProvider services,
        AgentKernelBuilderConfiguration configuration)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public async Task<Kernel> CreateAsync(CancellationToken cancellationToken = default)
    {
        if (_kernel is not null)
        {
            return _kernel;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_kernel is not null)
            {
                return _kernel;
            }

            AgentKernelBuilder builder = AgentKernelBuilder.Create();
            ConfigureFromServices(builder);
            _configuration.ConfigureBuilder?.Invoke(_services, builder);
            _kernel = await builder.BuildAsync(cancellationToken).ConfigureAwait(false);
            return _kernel;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ConfigureFromServices(AgentKernelBuilder builder)
    {
        ILoggerFactory? loggerFactory = _services.GetService<ILoggerFactory>();
        if (loggerFactory is not null)
        {
            builder.WithLoggerFactory(loggerFactory);
        }

        builder.WithRuntimeStore(_services.GetRequiredService<IAgentRuntimeStore>());
        builder.WithModelClient(_services.GetRequiredService<IModelClient>());

        IToolExecutor toolExecutor = _services.GetService<IToolExecutor>()
            ?? new ToolExecutorRouter(new Dictionary<string, IToolExecutor>());
        builder.WithToolExecutor(toolExecutor);

        IEmbeddingGenerator? embeddingGenerator = _services.GetService<IEmbeddingGenerator>();
        IVectorMemoryStore? vectorMemoryStore = _services.GetService<IVectorMemoryStore>();
        if (embeddingGenerator is not null && vectorMemoryStore is not null)
        {
            builder.WithVectorMemory(embeddingGenerator, vectorMemoryStore);
        }

        ConfigureOptionalService<ISkillRegistry>(builder, static (b, value) => b.WithSkillRegistry(value));
        ConfigureOptionalService<IToolCatalog>(builder, static (b, value) => b.WithToolCatalog(value));
        ConfigureOptionalService<IToolArgumentValidator>(builder, static (b, value) => b.WithToolArgumentValidator(value));
        ConfigureOptionalService<IToolRiskExplainer>(builder, static (b, value) => b.WithToolRiskExplainer(value));
        ConfigureOptionalService<IAgentProfileValidator>(builder, static (b, value) => b.WithAgentProfileValidator(value));
        ConfigureOptionalService<IAgentPolicyEvaluator>(builder, static (b, value) => b.WithPolicyEvaluator(value));
        ConfigureOptionalService<ICapabilityRegistry>(builder, static (b, value) => b.WithCapabilityRegistry(value));
        ConfigureOptionalService<ICapabilityPackLoader>(builder, static (b, value) => b.WithCapabilityPackLoader(value));
        ConfigureOptionalService<IAgentHostAdapter>(builder, static (b, value) => b.WithHostAdapter(value));
        ConfigureOptionalService<IMemoryContextPipeline>(builder, static (b, value) => b.WithMemoryContextPipeline(value));
        ConfigureOptionalService<IMemoryIngestionPipeline>(builder, static (b, value) => b.WithMemoryIngestionPipeline(value));
        ConfigureOptionalService<IMemoryDocumentChunker>(builder, static (b, value) => b.WithMemoryDocumentChunker(value));
        ConfigureOptionalService<IMemoryAccessPolicy>(builder, static (b, value) => b.WithMemoryAccessPolicy(value));
        ConfigureOptionalService<IMemoryAccessRecorder>(builder, static (b, value) => b.WithMemoryAccessRecorder(value));
        ConfigureOptionalService<IMemoryAccessAuditStore>(builder, static (b, value) => b.WithMemoryAccessAuditStore(value));
        ConfigureOptionalService<IModelInvocationExecutor>(builder, static (b, value) => b.WithModelInvocationExecutor(value));
        ConfigureOptionalService<IModelInvocationRecorder>(builder, static (b, value) => b.WithModelInvocationRecorder(value));
        ConfigureOptionalService<IModelInvocationAuditStore>(builder, static (b, value) => b.WithModelInvocationAuditStore(value));
        ConfigureOptionalService<IModelResponseValidator>(builder, static (b, value) => b.WithModelResponseValidator(value));
        ConfigureOptionalService<ITemplateRenderer>(builder, static (b, value) => b.WithTemplateRenderer(value));
        ConfigureOptionalService<IModelPromptComposer>(builder, static (b, value) => b.WithModelPromptComposer(value));
        ConfigureOptionalService<IAgentReasoningStrategy>(builder, static (b, value) => b.WithReasoningStrategy(value));
        ConfigureOptionalService<IAgentReasoningStrategyResolver>(builder, static (b, value) => b.WithReasoningStrategyResolver(value));
        ConfigureOptionalService<IToolExecutionRecorder>(builder, static (b, value) => b.WithToolExecutionRecorder(value));
        ConfigureOptionalService<IOrchestrationEventRecorder>(builder, static (b, value) => b.WithOrchestrationEventRecorder(value));
        ConfigureOptionalService<IOrchestrationEventStore>(builder, static (b, value) => b.WithOrchestrationEventStore(value));
        ConfigureOptionalService<IToolExecutionAuditStore>(builder, static (b, value) => b.WithToolExecutionAuditStore(value));
        ConfigureOptionalService<IAgentArtifactStore>(builder, static (b, value) => b.WithArtifactStore(value));
        ConfigureOptionalService<IToolExecutionPipeline>(builder, static (b, value) => b.WithToolExecutionPipeline(value));
        ConfigureOptionalService<IAgentRunControlStore>(builder, static (b, value) => b.WithRunControlStore(value));
        ConfigureOptionalService<IAgentRunJobStore>(builder, static (b, value) => b.WithRunJobStore(value));
        ConfigureOptionalService<IAgentPlanStore>(builder, static (b, value) => b.WithPlanStore(value));
        ConfigureOptionalService<IAgentPlanGenerator>(builder, static (b, value) => b.WithPlanGenerator(value));
        ConfigureOptionalService<IAgentPlanExecutor>(builder, static (b, value) => b.WithPlanExecutor(value));
        ConfigureOptionalService<IAgentRunJobRunner>(builder, static (b, value) => b.WithRunJobRunner(value));
        ConfigureOptionalService<IAgentRunJobScheduler>(builder, static (b, value) => b.WithRunJobScheduler(value));
        ConfigureOptionalService<IAgentRunSummaryReader>(builder, static (b, value) => b.WithSummaryReader(value));
        ConfigureOptionalService<IAgentRunSnapshotReader>(builder, static (b, value) => b.WithSnapshotReader(value));
        ConfigureOptionalService<IAgentRunTimelineReader>(builder, static (b, value) => b.WithTimelineReader(value));
    }

    private void ConfigureOptionalService<T>(
        AgentKernelBuilder builder,
        Func<AgentKernelBuilder, T, AgentKernelBuilder> configure)
        where T : class
    {
        T? service = _services.GetService<T>();
        if (service is not null)
        {
            configure(builder, service);
        }
    }
}
