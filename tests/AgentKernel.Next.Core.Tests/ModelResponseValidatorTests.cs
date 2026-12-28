using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;

namespace AgentKernel.Next.Core.Tests;

public sealed class ModelResponseValidatorTests
{
    [Fact]
    public void Validate_AcceptsJsonObjectResponse()
    {
        DefaultModelResponseValidator validator = new();

        ModelResponseValidationResult result = validator.Validate(
            CreateRequest(ModelResponseFormat.JsonObject()),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"status":"ok"}"""),
                Array.Empty<ToolCall>()));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void Validate_RejectsMalformedJsonObjectResponse()
    {
        DefaultModelResponseValidator validator = new();

        ModelResponseValidationResult result = validator.Validate(
            CreateRequest(ModelResponseFormat.JsonObject()),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "not json"),
                Array.Empty<ToolCall>()));

        Assert.False(result.IsValid);
        Assert.Contains("valid JSON", result.Error);
    }

    [Fact]
    public void Validate_RejectsJsonSchemaMissingRequiredProperty()
    {
        DefaultModelResponseValidator validator = new();

        ModelResponseValidationResult result = validator.Validate(
            CreateRequest(ModelResponseFormat.ForJsonSchema(
                "status_response",
                """
                {
                  "type": "object",
                  "properties": {
                    "status": { "type": "string" }
                  },
                  "required": ["status"],
                  "additionalProperties": false
                }
                """)),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, "{}"),
                Array.Empty<ToolCall>()));

        Assert.False(result.IsValid);
        Assert.Contains("status", result.Error);
    }

    [Fact]
    public void Validate_RejectsJsonSchemaWrongPrimitiveType()
    {
        DefaultModelResponseValidator validator = new();

        ModelResponseValidationResult result = validator.Validate(
            CreateRequest(ModelResponseFormat.ForJsonSchema(
                "status_response",
                """
                {
                  "type": "object",
                  "properties": {
                    "status": { "type": "string" }
                  },
                  "required": ["status"]
                }
                """)),
            new ModelCompletionResponse(
                MultimodalMessageFactory.Text(MessageRole.Assistant, """{"status":123}"""),
                Array.Empty<ToolCall>()));

        Assert.False(result.IsValid);
        Assert.Contains("must be string", result.Error);
    }

    private static ModelCompletionRequest CreateRequest(ModelResponseFormat responseFormat)
    {
        AgentProfile agent = AgentProfile.CreateBasic("agent-validator", "Validator", "Test agent.");
        SessionDescriptor session = new("session-validator", agent.AgentId, DateTimeOffset.UtcNow);
        ConversationThread thread = new(
            "thread-validator",
            session.SessionId,
            agent.AgentId,
            ConversationThreadStatus.Active,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        MultimodalMessage message = MultimodalMessageFactory.Text(MessageRole.User, "validate");
        MemoryContextEnvelope memoryContext = new(
            new[] { message },
            Array.Empty<RetrievedMemoryItem>(),
            new[] { message });

        return new ModelCompletionRequest(
            session,
            thread,
            agent,
            null,
            new[] { message },
            memoryContext,
            Array.Empty<SkillDefinition>(),
            Array.Empty<ToolDefinition>(),
            0,
            responseFormat);
    }
}
