using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Infrastructure.FileSystem;

/// <summary>The existing aggregate CAS and joint authority guard own verification feedback writes.</summary>
public sealed partial class FileSystemAgentStore : IAgentExecutionVerificationFeedbackStore
{
    public ExecutionVerificationFeedbackStoreDescriptor VerificationFeedbackStoreDescriptor =>
        new(BudgetStoreDescriptor.StorageIdentity, ExecutionVerificationFeedbackRules.StoreProtocol);
}
