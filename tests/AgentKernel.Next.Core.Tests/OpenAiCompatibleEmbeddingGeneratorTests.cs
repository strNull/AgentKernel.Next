using System.Net;
using System.Text;
using System.Text.Json;
using AgentKernel.Next.Providers.OpenAICompatibleEmbedding;

namespace AgentKernel.Next.Core.Tests;

public sealed class OpenAiCompatibleEmbeddingGeneratorTests
{
    [Fact]
    public async Task GenerateAsync_ReturnsEmbedding()
    {
        CapturingHandler handler = new(
            """
            {
              "data": [
                {
                  "embedding": [0.1, -0.2, 3.5]
                }
              ]
            }
            """);
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(handler);

        IReadOnlyList<float> embedding = await generator.GenerateAsync("hello memory");

        Assert.Equal(new[] { 0.1f, -0.2f, 3.5f }, embedding);
    }

    [Fact]
    public async Task GenerateAsync_SendsModelInputAndAuthorizationHeader()
    {
        CapturingHandler handler = new(
            """
            {
              "data": [
                {
                  "embedding": [1, 2]
                }
              ]
            }
            """);
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(handler);

        await generator.GenerateAsync("semantic text");

        using JsonDocument document = JsonDocument.Parse(handler.RequestBody);
        Assert.Equal("embedding-test-model", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("semantic text", document.RootElement.GetProperty("input").GetString());
        Assert.Equal(HttpMethod.Post, handler.Request?.Method);
        Assert.Equal("https://example.test/v1/embeddings", handler.Request?.RequestUri?.ToString());
        Assert.Equal("Bearer", handler.Request?.Headers.Authorization?.Scheme);
        Assert.Equal("test-key", handler.Request?.Headers.Authorization?.Parameter);
        Assert.DoesNotContain("test-key", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_RejectsEmptyInputBeforeHttpCall()
    {
        CapturingHandler handler = new("{}");
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(handler);

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
            () => generator.GenerateAsync("   "));

        Assert.Contains("input cannot be empty", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GenerateAsync_ThrowsClearErrorForHttpFailure(HttpStatusCode statusCode)
    {
        CapturingHandler handler = new(
            """{"error":"provider rejected request"}""",
            statusCode);
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(handler);

        HttpRequestException exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => generator.GenerateAsync("hello"));

        Assert.Equal(statusCode, exception.StatusCode);
        Assert.Contains("OpenAICompatibleEmbedding", exception.Message, StringComparison.Ordinal);
        Assert.Contains("embedding-test-model", exception.Message, StringComparison.Ordinal);
        Assert.Contains(((int)statusCode).ToString(), exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("test-key", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenResponseIsMissingData()
    {
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(new CapturingHandler("{}"));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync("hello"));

        Assert.Contains("missing 'data'", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("embedding-test-model", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenResponseDataIsEmpty()
    {
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(new CapturingHandler("""{"data":[]}"""));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync("hello"));

        Assert.Contains("'data' is empty", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenResponseIsMissingEmbedding()
    {
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(new CapturingHandler("""{"data":[{}]}"""));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync("hello"));

        Assert.Contains("missing 'embedding'", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenEmbeddingIsEmpty()
    {
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(new CapturingHandler("""{"data":[{"embedding":[]}]}"""));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync("hello"));

        Assert.Contains("embedding is empty", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateAsync_ThrowsWhenResponseJsonIsInvalid()
    {
        OpenAiCompatibleEmbeddingGenerator generator = CreateGenerator(new CapturingHandler("""{"data":["""));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => generator.GenerateAsync("hello"));

        Assert.Contains("could not be parsed as JSON", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("embedding-test-model", exception.Message, StringComparison.Ordinal);
    }

    private static OpenAiCompatibleEmbeddingGenerator CreateGenerator(CapturingHandler handler)
    {
        return new OpenAiCompatibleEmbeddingGenerator(
            new OpenAiCompatibleEmbeddingOptions(
                new Uri("https://example.test/v1/embeddings"),
                "test-key",
                "embedding-test-model",
                TimeSpan.FromSeconds(5),
                "AgentKernel.Next.Tests"),
            new HttpClient(handler));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _responseBody;
        private readonly HttpStatusCode _statusCode;

        public CapturingHandler(
            string responseBody,
            HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _responseBody = responseBody;
            _statusCode = statusCode;
        }

        public int CallCount { get; private set; }

        public HttpRequestMessage? Request { get; private set; }

        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Request = request;
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
