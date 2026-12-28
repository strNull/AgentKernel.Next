using AgentKernel.Next.Abstractions;
using AgentKernel.Next.Core;
using AgentKernel.Next.Infrastructure.Sqlite;

await using var kernel = await AgentKernelBuilder.Create()
    .WithModelClient(new LocalModel())
    .WithSqliteRuntimeStore(Path.Combine(AppContext.BaseDirectory, "example.sqlite"))
    .WithToolExecutor(new ToolExecutorRouter(new Dictionary<string, IToolExecutor>()))
    .BuildAsync();
var agent = AgentProfile.CreateBasic("local", "Reader", "Reply briefly.",
    new AgentExecutionPolicy(AllowToolCalls: false));
var result = await kernel.RunAsync(agent, new AgentHostTurnInput(Guid.NewGuid().ToString("N"), "Ping"));
if (!result.IsCompleted || result.PendingApproval != null ||
    result.AssistantMessage?.GetPrimaryText() != "Pong")
    throw new InvalidOperationException($"Unexpected state {result.Thread.Status}");
Console.WriteLine($"Pong · Runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

sealed class LocalModel : IModelClient
{
    public Task<ModelCompletionResponse> CompleteAsync(ModelCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ModelCompletionResponse(
            MultimodalMessageFactory.Text(MessageRole.Assistant, "Pong"), []));
    }
}
