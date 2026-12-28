using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.InMemory;
using AgentKernel.Next.Providers.OpenAICompatible;

namespace AgentKernel.Next.Core.Tests;

public sealed class ModelContextBudgetTests
{
    [Fact]
    public void ModelInputTokenEstimate_LegacyJsonDefaultsTypedSemanticsToUnspecified()
    {
        ModelInputTokenEstimate? restored = System.Text.Json.JsonSerializer.Deserialize<ModelInputTokenEstimate>(
            """{"TokenCount":12,"EstimatorName":"legacy-estimator","Metadata":{"enforcement":"exact"}}""");

        Assert.NotNull(restored);
        Assert.Equal(12, restored.TokenCount);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Unspecified, restored.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Unspecified, restored.Confidence);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_ReportsEstimatedInputBudgetOverflow()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 101 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelCompletionRequest modelRequest = CreateModelRequest();

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(modelRequest)
            {
                InputTokenEstimate = EnforceableEstimate(101, "test-tokenizer")
            });

        Assert.False(result.IsCompatible);
        Assert.Contains(result.Issues, issue =>
            issue.Code == ModelRequestCompatibilityIssueCodes.EstimatedInputTokensExceeded);
        ModelContextBudgetSnapshot budget = Assert.IsType<ModelContextBudgetSnapshot>(result.ContextBudget);
        Assert.Equal(100, budget.MaxInputTokens);
        Assert.Equal(20, budget.MaxOutputTokens);
        Assert.Equal(101, budget.InputEstimate?.TokenCount);
        Assert.Equal("test-tokenizer", budget.InputEstimate?.EstimatorName);
        Assert.Equal(0, budget.RemainingInputTokens);
        Assert.Equal(1, budget.InputTokenOverage);
        Assert.False(budget.FitsInputLimit);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_AllowsEstimateEqualToEffectiveInputBudget()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 100 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelInputTokenEstimate estimate = EnforceableEstimate(100, "test-tokenizer");

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                InputTokenEstimate = estimate
            });

        Assert.True(result.IsCompatible);
        Assert.Equal(100L, result.ContextBudget?.AccountedInputTokens);
        Assert.Equal(0, result.ContextBudget?.RemainingInputTokens);
        Assert.Equal(0, result.ContextBudget?.InputTokenOverage);
        Assert.True(result.ContextBudget?.FitsInputLimit);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectAdvisoryHeuristic()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 50 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelInputTokenEstimate advisoryEstimate = new(
            150,
            "advisory-estimator",
            new Dictionary<string, string>
            {
                ["uncertainty"] = "coarse-heuristic",
                ["enforcement"] = "advisory"
            })
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
        ModelCompletionRequest modelRequest = CreateModelRequest() with
        {
            ActiveContext = new ModelActiveContextSnapshot(
                ModelActiveContextBasis.EstimateOnly,
                InputRevision: null,
                EffectiveInputTokens: 150,
                EffectiveInputCapacity: 100,
                FullEstimate: advisoryEstimate,
                Uncertainty: "coarse-heuristic")
        };

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(modelRequest)
            {
                InputTokenEstimate = advisoryEstimate,
                ActiveContext = modelRequest.ActiveContext
            });

        Assert.True(result.IsCompatible);
        Assert.Equal(150L, result.ContextBudget?.AccountedInputTokens);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(0, result.ContextBudget?.RemainingInputTokens);
        Assert.Equal(50, result.ContextBudget?.InputTokenOverage);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Advisory, advisoryEstimate.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Low, advisoryEstimate.Confidence);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("malformed", "definitely")]
    [InlineData("exact", "high")]
    public async Task PreflightModelRequestAsync_MetadataCannotAuthorizeHardRejection(
        string? enforcement,
        string? confidence)
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 150 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        Dictionary<string, string> metadata = new();
        if (enforcement is not null)
        {
            metadata["enforcement"] = enforcement;
        }

        if (confidence is not null)
        {
            metadata["confidence"] = confidence;
        }

        ModelInputTokenEstimate metadataOnlyEstimate = new(
            150,
            "metadata-only-estimator",
            metadata);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                InputTokenEstimate = metadataOnlyEstimate
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(50, result.ContextBudget?.InputTokenOverage);
        Assert.Equal(ModelInputTokenEstimateEnforcement.Unspecified, metadataOnlyEstimate.Enforcement);
        Assert.Equal(ModelInputTokenEstimateConfidence.Unspecified, metadataOnlyEstimate.Confidence);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectEnforceableLowConfidenceEstimate()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 150 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelInputTokenEstimate estimate = new(150, "low-confidence-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                InputTokenEstimate = estimate
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(50, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DistinguishesUnknownFromKnownLowConfidenceEstimate()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelRequestPreflightResult unknown = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest()));
        ModelInputTokenEstimate lowConfidence = new(150, "low-confidence-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
        ModelRequestPreflightResult knownLowConfidence = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                InputTokenEstimate = lowConfidence
            });

        Assert.Null(unknown.ContextBudget?.AccountedInputTokens);
        Assert.Null(unknown.ContextBudget?.InputTokenOverage);
        Assert.Equal(150L, knownLowConfidence.ContextBudget?.AccountedInputTokens);
        Assert.Equal(50, knownLowConfidence.ContextBudget?.InputTokenOverage);
        Assert.Null(knownLowConfidence.ContextBudget?.FitsInputLimit);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotDeriveInputBudgetFromOutputLimitOrActiveCapacity()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 90 },
            maxInputTokens: 100,
            maxOutputTokens: 500);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelInputTokenEstimate estimate = EnforceableEstimate(90);
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.EstimateOnly,
            InputRevision: "estimate-revision",
            EffectiveInputTokens: 90,
            EffectiveInputCapacity: 1,
            FullEstimate: estimate);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                InputTokenEstimate = estimate,
                ActiveContext = activeContext
            });

        Assert.True(result.IsCompatible);
        Assert.Equal(100, result.ContextBudget?.MaxInputTokens);
        Assert.Equal(500, result.ContextBudget?.MaxOutputTokens);
        Assert.True(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(10, result.ContextBudget?.RemainingInputTokens);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_HardRejectsExactProviderObservation()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "observed-revision",
            InputTokens: 120,
            ComponentCount: 2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObserved,
            InputRevision: baseline.InputRevision,
            EffectiveInputTokens: baseline.InputTokens,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest(
                CreateInputSnapshot("observed-revision", componentCount: 2)))
            {
                ActiveContext = activeContext
            });

        Assert.False(result.IsCompatible);
        Assert.False(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectMismatchedProviderObservationRevision()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "observed-revision",
            120,
            2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObserved,
            InputRevision: "different-revision",
            EffectiveInputTokens: baseline.InputTokens,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest(
                CreateInputSnapshot("current-revision", componentCount: 2)))
            {
                ActiveContext = activeContext
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_HardRejectsObservedBaselinePlusEnforceableHighSuffix()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "baseline-revision",
            90,
            2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelInputTokenEstimate suffix = EnforceableEstimate(30, "verified-suffix-estimator");
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix,
            InputRevision: "current-revision",
            EffectiveInputTokens: 120,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline,
            EstimatedSuffix: suffix);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest(
                CreateInputSnapshot("current-revision", componentCount: 3)))
            {
                ActiveContext = activeContext
            });

        Assert.False(result.IsCompatible);
        Assert.False(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectInconsistentObservedSuffixAccounting()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "baseline-revision",
            90,
            2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix,
            InputRevision: "current-revision",
            EffectiveInputTokens: 120,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline,
            EstimatedSuffix: EnforceableEstimate(1, "verified-suffix-estimator"));

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest(
                CreateInputSnapshot("current-revision", componentCount: 3)))
            {
                ActiveContext = activeContext
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectObservedBaselinePlusAdvisorySuffix()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "baseline-revision",
            90,
            2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelInputTokenEstimate suffix = new(30, "mixed-suffix-estimator")
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Advisory,
            Confidence = ModelInputTokenEstimateConfidence.Low
        };
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix,
            InputRevision: "current-revision",
            EffectiveInputTokens: 120,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline,
            EstimatedSuffix: suffix);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest(
                CreateInputSnapshot("current-revision", componentCount: 3)))
            {
                ActiveContext = activeContext
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotImplicitlyTrustActiveContextCopiedWithChangedInput()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 101 },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelCompletionRequest stalePreparedRequest = CreateModelRequest() with
        {
            ActiveContext = new ModelActiveContextSnapshot(
                ModelActiveContextBasis.EstimateOnly,
                InputRevision: "stale",
                EffectiveInputTokens: 10,
                EffectiveInputCapacity: 100,
                FullEstimate: new ModelInputTokenEstimate(10, "stale-estimator"))
        };
        ModelCompletionRequest changedRequest = stalePreparedRequest with
        {
            Messages = stalePreparedRequest.Messages
                .Append(MultimodalMessageFactory.Text(MessageRole.User, "new model-visible input"))
                .ToArray()
        };

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(changedRequest)
            {
                InputTokenEstimate = EnforceableEstimate(101, "fresh-estimator")
            });

        Assert.False(result.IsCompatible);
        Assert.Equal(101L, result.ContextBudget?.AccountedInputTokens);
        Assert.Null(result.ContextBudget?.ActiveContext);
    }

    [Fact]
    public async Task PreflightModelRequestAsync_DoesNotHardRejectObservedContextWithoutCurrentSnapshotIdentity()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 100,
            maxOutputTokens: 20);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        ModelObservedInputBaseline baseline = new(
            "observed-revision",
            120,
            2,
            "budget-provider",
            "budget-model",
            "projection-v1",
            DateTimeOffset.UtcNow);
        ModelActiveContextSnapshot activeContext = new(
            ModelActiveContextBasis.ProviderObserved,
            InputRevision: baseline.InputRevision,
            EffectiveInputTokens: baseline.InputTokens,
            EffectiveInputCapacity: 100,
            ObservedBaseline: baseline);

        ModelRequestPreflightResult result = await kernel.PreflightModelRequestAsync(
            new ModelRequestPreflightRequest(CreateModelRequest())
            {
                ActiveContext = activeContext
            });

        Assert.True(result.IsCompatible);
        Assert.Null(result.ContextBudget?.FitsInputLimit);
        Assert.Equal(20, result.ContextBudget?.InputTokenOverage);
    }

    [Fact]
    public async Task RunAsync_RejectsEstimatedInputBudgetOverflowBeforeCallingProvider()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 65 },
            maxInputTokens: 64,
            maxOutputTokens: 16,
            enforceableEstimates: true);
        AgentKernel kernel = await CreateKernelAsync(modelClient);
        AgentProfile agent = CreateAgent("runtime");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(
                agent,
                CreateRunRequest("runtime")));

        Assert.Contains("estimated input token", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, modelClient.CallCount);
        Assert.Equal(1, modelClient.EstimateCount);
        ModelCompletionRequest estimatedRequest = Assert.Single(modelClient.EstimatedRequests);
        Assert.Contains(estimatedRequest.Messages, message => message.Role == MessageRole.System);
        Assert.Contains(estimatedRequest.Messages, message => message.Role == MessageRole.User);
    }

    [Fact]
    public async Task RunAsync_AllowsUnknownEstimateWithoutGuessing()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { null },
            maxInputTokens: 1,
            maxOutputTokens: 1,
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "ok"),
                Array.Empty<ToolCall>()));
        AgentKernel kernel = await CreateKernelAsync(modelClient);

        AgentRunResult result = await kernel.RunAsync(
            CreateAgent("unknown"),
            CreateRunRequest("unknown"));

        Assert.True(result.IsCompleted);
        Assert.Equal("ok", result.AssistantMessage?.GetPrimaryText());
        Assert.Equal(1, modelClient.EstimateCount);
        Assert.Equal(1, modelClient.CallCount);
    }

    [Fact]
    public async Task RunAsync_ReestimatesRepairRequestBeforeSecondProviderCall()
    {
        EstimatingModelClient modelClient = new(
            new int?[] { 10, 101 },
            maxInputTokens: 100,
            maxOutputTokens: 20,
            enforceableEstimates: true,
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not json"),
                Array.Empty<ToolCall>()));
        AgentKernel kernel = await CreateKernelAsync(modelClient);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => kernel.RunAsync(
                CreateAgent("repair"),
                CreateRunRequest(
                    "repair",
                    new AgentRunOptions(ResponseFormat: ModelResponseFormat.JsonObject()))));

        Assert.Contains("estimated input token", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, modelClient.EstimateCount);
        Assert.Equal(1, modelClient.CallCount);
        Assert.Equal(2, modelClient.EstimatedRequests.Count);
        Assert.Contains(
            modelClient.EstimatedRequests[1].Messages,
            message => message.Role == MessageRole.System &&
                       message.GetPrimaryText().Contains("Validation error", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_UsesExplicitAdvisoryProviderEstimatorBeforeSendingHttpRequest()
    {
        SuccessfulSendHandler handler = new();
        OpenAiCompatibleModelClient modelClient = new(
            new OpenAiCompatibleModelOptions(
                new Uri("https://example.test/v1/chat/completions"),
                "test-model",
                "test-key",
                SupportsStreaming: false,
                MaxInputTokens: 1,
                EnableAdvisoryUtf8ByteInputTokenHeuristic: true),
            new HttpClient(handler));
        AgentKernel kernel = await CreateKernelAsync(modelClient);

        AgentRunResult result = await kernel.RunAsync(
            CreateAgent("production-estimator"),
            CreateRunRequest("production-estimator"));

        Assert.True(result.IsCompleted);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task RunAsync_RepairUsesObservedInputBaselinePlusEstimatedAppendedMessages()
    {
        SnapshottingModelClient modelClient = new(
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not json"),
                Array.Empty<ToolCall>())
            {
                ProviderReportedUsage = new ModelProviderReportedTokenUsage(InputTokens: 50)
            },
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"ok":true}"""),
                Array.Empty<ToolCall>())
            {
                ProviderReportedUsage = new ModelProviderReportedTokenUsage(InputTokens: 60)
            });
        AgentKernel kernel = await CreateKernelAsync(modelClient);

        AgentRunResult result = await kernel.RunAsync(
            CreateAgent("observed-repair"),
            CreateRunRequest(
                "observed-repair",
                new AgentRunOptions(ResponseFormat: ModelResponseFormat.JsonObject())));

        Assert.True(result.IsCompleted);
        Assert.Equal(2, modelClient.Requests.Count);
        ModelCompletionRequest repairRequest = modelClient.Requests[1];
        Assert.Equal(
            ModelActiveContextBasis.ProviderObservedBaselinePlusEstimatedSuffix,
            repairRequest.ActiveContext?.Basis);
        Assert.Equal(50L, repairRequest.ActiveContext?.ObservedBaseline?.InputTokens);
        Assert.False(string.IsNullOrWhiteSpace(
            repairRequest.ActiveContext?.ObservedBaseline?.InvocationId));
        Assert.Equal(1, repairRequest.ActiveContext?.ObservedBaseline?.InvocationAttempt);
        Assert.Equal(20, repairRequest.ActiveContext?.EstimatedSuffix?.TokenCount);
        Assert.NotEqual(
            modelClient.Requests[0].InputSnapshot?.Revision,
            repairRequest.InputSnapshot?.Revision);
    }

    private static Task<AgentKernel> CreateKernelAsync(IModelClient modelClient)
    {
        return AgentKernelBuilder.Create()
            .WithInMemoryRuntimeStore()
            .WithModelClient(modelClient)
            .WithToolExecutor(new NoOpToolExecutor())
            .BuildAsync();
    }

    private static AgentProfile CreateAgent(string suffix)
    {
        return AgentProfile.CreateBasic(
            $"agent-model-budget-{suffix}",
            "Model Budget",
            "Test runtime budget enforcement.");
    }

    private static AgentRunRequest CreateRunRequest(
        string suffix,
        AgentRunOptions? options = null)
    {
        return new AgentRunRequest(
            $"session-model-budget-{suffix}",
            MultimodalMessageFactory.Text(MessageRole.User, "hello"),
            $"thread-model-budget-{suffix}",
            Options: options);
    }

    private static ModelCompletionRequest CreateModelRequest(ModelInputSnapshot? inputSnapshot = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        AgentProfile agent = CreateAgent("preflight");
        SessionDescriptor session = new("session-model-budget-preflight", agent.AgentId, now);
        ConversationThread thread = new(
            "thread-model-budget-preflight",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            now,
            now);
        MultimodalMessage userMessage = MultimodalMessageFactory.Text(MessageRole.User, "hello");
        MemoryContextEnvelope memory = new(
            new[] { userMessage },
            Array.Empty<RetrievedMemoryItem>(),
            new[] { userMessage });

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            Checkpoint: null,
            memory.ModelMessages,
            memory,
            Array.Empty<SkillDefinition>(),
            Array.Empty<ToolDefinition>(),
            Iteration: 0)
        {
            InputSnapshot = inputSnapshot
        };
    }

    private static ModelInputSnapshot CreateInputSnapshot(string revision, int componentCount)
    {
        ModelInputComponentSnapshot[] components = Enumerable.Range(0, componentCount)
            .Select(index => new ModelInputComponentSnapshot(
                $"message:{index}",
                ModelInputComponentKind.Message,
                $"fingerprint:{index}"))
            .ToArray();

        return new ModelInputSnapshot(
            "budget-provider",
            "budget-model",
            "projection-v1",
            revision,
            components);
    }

    private static ModelInputTokenEstimate EnforceableEstimate(
        int tokenCount,
        string estimatorName = "verified-test-tokenizer")
    {
        return new ModelInputTokenEstimate(tokenCount, estimatorName)
        {
            Enforcement = ModelInputTokenEstimateEnforcement.Enforceable,
            Confidence = ModelInputTokenEstimateConfidence.High
        };
    }

    private sealed class EstimatingModelClient :
        IModelClient,
        IModelClientCapabilityProvider,
        IModelInputTokenEstimator
    {
        private readonly Queue<int?> _estimatedInputTokens;
        private readonly Queue<ModelCompletionResponse> _responses;
        private readonly bool _enforceableEstimates;

        public EstimatingModelClient(
            IEnumerable<int?> estimatedInputTokens,
            int maxInputTokens,
            int maxOutputTokens,
            params ModelCompletionResponse[] responses)
            : this(
                estimatedInputTokens,
                maxInputTokens,
                maxOutputTokens,
                enforceableEstimates: false,
                responses)
        {
        }

        public EstimatingModelClient(
            IEnumerable<int?> estimatedInputTokens,
            int maxInputTokens,
            int maxOutputTokens,
            bool enforceableEstimates,
            params ModelCompletionResponse[] responses)
        {
            _estimatedInputTokens = new Queue<int?>(estimatedInputTokens);
            _responses = new Queue<ModelCompletionResponse>(responses);
            _enforceableEstimates = enforceableEstimates;
            Capabilities = new ModelClientCapabilities(
                "budget-provider",
                "budget-model",
                SupportsStructuredOutput: true,
                MaxInputTokens: maxInputTokens,
                MaxOutputTokens: maxOutputTokens,
                StructuredOutputFormat: ModelStructuredOutputFormat.OpenAiResponseFormat);
        }

        public int CallCount { get; private set; }

        public int EstimateCount { get; private set; }

        public List<ModelCompletionRequest> EstimatedRequests { get; } = new();

        public ModelClientCapabilities Capabilities { get; }

        public ModelInputTokenEstimate? EstimateInputTokens(ModelCompletionRequest request)
        {
            EstimateCount++;
            EstimatedRequests.Add(request);
            int? tokenCount = _estimatedInputTokens.Dequeue();
            return tokenCount is null
                ? null
                : _enforceableEstimates
                    ? EnforceableEstimate(tokenCount.Value, "test-tokenizer")
                    : new ModelInputTokenEstimate(tokenCount.Value, "test-tokenizer");
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class NoOpToolExecutor : IToolExecutor
    {
        public Task<ToolResult> ExecuteAsync(
            ToolCall toolCall,
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ToolResult(toolCall.CallId, toolCall.ToolId, true, "ok"));
        }
    }

    private sealed class SuccessfulSendHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""")
            });
        }
    }

    private sealed class SnapshottingModelClient :
        IModelClient,
        IModelClientCapabilityProvider,
        IModelInputTokenEstimator,
        IModelInputSnapshotProvider
    {
        private readonly Queue<ModelCompletionResponse> _responses;

        public SnapshottingModelClient(params ModelCompletionResponse[] responses)
        {
            _responses = new Queue<ModelCompletionResponse>(responses);
        }

        public List<ModelCompletionRequest> Requests { get; } = new();

        public ModelClientCapabilities Capabilities { get; } = new(
            "snapshot-provider",
            "snapshot-model",
            SupportsStructuredOutput: true,
            MaxInputTokens: 1000,
            StructuredOutputFormat: ModelStructuredOutputFormat.ProviderNative);

        public ModelInputSnapshot CreateInputSnapshot(ModelCompletionRequest request)
        {
            List<ModelInputComponentSnapshot> components = new();
            if (request.ResponseFormat is not null)
            {
                components.Add(new ModelInputComponentSnapshot(
                    "response-format",
                    ModelInputComponentKind.ResponseFormat,
                    request.ResponseFormat.Kind.ToString(),
                    new ModelInputTokenEstimate(5, "snapshot-test-estimator"))
                {
                    EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
                });
            }

            for (int index = 0; index < request.Messages.Count; index++)
            {
                MultimodalMessage message = request.Messages[index];
                components.Add(new ModelInputComponentSnapshot(
                    $"message:{index}",
                    ModelInputComponentKind.Message,
                    $"{message.Role}:{message.GetPrimaryText()}",
                    new ModelInputTokenEstimate(10, "snapshot-test-estimator"))
                {
                    EstimateRole = ModelInputComponentEstimateRole.AppendMarginal
                });
            }

            int fullCount = components.Sum(component => component.Estimate!.TokenCount);
            return new ModelInputSnapshot(
                Capabilities.ProviderName,
                Capabilities.ModelName,
                "snapshot-test-v1",
                string.Join("|", components.Select(component => component.Fingerprint)),
                components,
                new ModelInputTokenEstimate(fullCount, "snapshot-test-estimator"));
        }

        public ModelInputTokenEstimate? EstimateInputTokens(ModelCompletionRequest request)
        {
            return CreateInputSnapshot(request).FullEstimate;
        }

        public Task<ModelCompletionResponse> CompleteAsync(
            ModelCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
