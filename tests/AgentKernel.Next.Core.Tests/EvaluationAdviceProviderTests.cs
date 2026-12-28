using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Providers.OpenAICompatible;
using AgentKernel.Next.Providers.OpenAIResponses;

namespace AgentKernel.Next.Core.Tests;

public sealed class EvaluationAdviceProviderTests
{
    internal const string Advice = "{\"conclusion\":\"AppearsSupported\",\"evidenceIndices\":[0],\"gaps\":[]}";
    private static ModelCompletionRequest Request()
    {
        var input = DecisionProtocolFixture.Request();
        return DecisionProtocolFixture.ModelRequest(input, DecisionProtocolFixture.Record(input)) with
        {
            AvailableTools = [],
            ResponseFormat = ModelResponseFormat.Text(maxRepairAttempts: 0),
            AssistantResponseRequirement = ModelAssistantResponseRequirement.SingleCompleteTextV1
        };
    }

    internal static string Body(bool responses, string? text = null) => responses
        ? System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "resp_fixture", status = "completed",
            output = new object[] { new { id = "msg_fixture", type = "message", role = "assistant", status = "completed",
                content = new[] { new { type = "output_text", text = text ?? Advice } } } },
            usage = new { input_tokens = 13, output_tokens = 7, total_tokens = 21 }
        })
        : System.Text.Json.JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = text ?? Advice } } },
            usage = new { prompt_tokens = 13, completion_tokens = 7, total_tokens = 21 }
        });

    internal static IModelClient Client(bool responses, HttpClient? normalTransport = null) => responses
        ? new OpenAiResponsesModelClient(new(new Uri("https://example.invalid/v1/responses"), "fixture-model", "synthetic-key"), normalTransport)
        : new OpenAiCompatibleModelClient(new(new Uri("https://example.invalid/v1/chat/completions"), "fixture-model", "synthetic-key"), normalTransport);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlledPath_ReusesWireAndProviderUsage_WithoutUsingUnverifiedInjectedHandler(bool responses)
    {
        using var unknown = new HttpClient(new CountingHandler(_ => throw new InvalidOperationException("unknown-handler-called")));
        var model = (IControlledSingleSubmissionModelClient)Client(responses, unknown);
        var handler = new CountingHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Body(responses)) });
        var transport = new SingleSubmissionModelTransport(() => handler);
        var request = Request();
        var snapshot = model.CreateSingleSubmissionInputSnapshot(request);
        var result = await model.CompleteSingleSubmissionAsync(request, transport, CancellationToken.None);
        Assert.Single(handler.Bodies);
        Assert.Equal(Advice, result.AssistantMessage!.GetPrimaryText());
        Assert.Null(result.AssistantMessage.ProviderContinuation);
        Assert.Empty(result.ToolCalls);
        Assert.Equal(snapshot.Revision, result.InputSnapshot!.Revision);
        Assert.Equal(21, result.ProviderReportedUsage!.TotalTokens);
        Assert.DoesNotContain("kernel.propose_turn", handler.Bodies[0]);
        Assert.DoesNotContain("synthetic-key", handler.Bodies[0]);
    }

    [Theory]
    [InlineData(false, 429)]
    [InlineData(true, 429)]
    [InlineData(false, 307)]
    [InlineData(true, 307)]
    public async Task Failure_ConsumesOneTransportSubmission_WithoutProviderBodyDisclosure(bool responses, int status)
    {
        var handler = new CountingHandler(_ => new((HttpStatusCode)status)
        {
            Content = new StringContent("secret-response-body")
        });
        var model = (IControlledSingleSubmissionModelClient)Client(responses);
        var exception = await Assert.ThrowsAsync<ModelProviderException>(() => model.CompleteSingleSubmissionAsync(
            Request(), new SingleSubmissionModelTransport(() => handler), CancellationToken.None));
        Assert.Single(handler.Bodies);
        Assert.DoesNotContain("secret-response-body", exception.ToString());
    }

    [Theory]
    [InlineData("refusal")]
    [InlineData("multiple")]
    [InlineData("truncated")]
    [InlineData("commentary")]
    [InlineData("tool")]
    public async Task Responses_RejectsNonCanonicalTextBeforeAdviceParsing(string kind)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Body(true))!;
        var output = json["output"]!.AsArray();
        if (kind == "refusal")
            output[0]!["content"] = System.Text.Json.Nodes.JsonNode.Parse("[{\"type\":\"refusal\",\"refusal\":\"secret-refusal\"}]");
        if (kind == "multiple") output.Add(output[0]!.DeepClone());
        if (kind == "truncated") json["status"] = "incomplete";
        if (kind == "commentary") output[0]!["phase"] = "commentary";
        if (kind == "tool") output.Add(System.Text.Json.Nodes.JsonNode.Parse(
            "{\"id\":\"f\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"c\",\"name\":\"execute\",\"arguments\":\"{}\"}"));
        var handler = new CountingHandler(_ => new(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString()) });
        var model = (IControlledSingleSubmissionModelClient)Client(true);
        await Assert.ThrowsAsync<ModelProviderException>(() => model.CompleteSingleSubmissionAsync(
            Request(), new SingleSubmissionModelTransport(() => handler), CancellationToken.None));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Transport_RefusesToSerializeTheSameBodyTwice()
    {
        var handler = new ReplayingHandler();
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.invalid") { Content = new StringContent("evidence") };
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            new SingleSubmissionModelTransport(() => handler).SendAsync(request, CancellationToken.None));
        Assert.Equal(1, handler.Writes);
    }

    [Fact]
    public async Task ControlledRealHttpTransport_DoesNotFollowRedirect()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? line;
            do { line = await reader.ReadLineAsync(timeout.Token); } while (!string.IsNullOrEmpty(line));
            char[] body = new char[1];
            Assert.Equal(1, await reader.ReadBlockAsync(body.AsMemory(), timeout.Token));
            byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/retry\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
        }, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/first") { Content = new StringContent("x") };
        using var result = await new SingleSubmissionModelTransport().SendAsync(request, timeout.Token);
        await server;
        Assert.Equal(HttpStatusCode.TemporaryRedirect, result.StatusCode);
        Assert.False(listener.Pending());
    }

    internal sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpVersion.Version11, request.Version);
            Assert.Equal(HttpVersionPolicy.RequestVersionExact, request.VersionPolicy);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }

    private sealed class ReplayingHandler : HttpMessageHandler
    {
        internal int Writes;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            Writes++;
            await request.Content.CopyToAsync(Stream.Null, cancellationToken);
            Writes++;
            return new(HttpStatusCode.OK);
        }
    }
}
