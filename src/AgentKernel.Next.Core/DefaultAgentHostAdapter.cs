using AgentKernel.Next.Abstractions;

namespace AgentKernel.Next.Core;

/// <summary>
/// Default adapter that normalizes host input into kernel workflow requests.
/// </summary>
public sealed class DefaultAgentHostAdapter : IAgentHostAdapter
{
    public static DefaultAgentHostAdapter Instance { get; } = new();

    public MultimodalMessage ToUserMessage(AgentHostTurnInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        List<MessagePart> parts = new();
        if (!string.IsNullOrWhiteSpace(input.Text))
        {
            parts.Add(new TextMessagePart(input.Text));
        }

        foreach (AgentHostAttachment attachment in input.Attachments ?? Array.Empty<AgentHostAttachment>())
        {
            parts.Add(ToMessagePart(attachment));
        }

        if (parts.Count == 0)
        {
            throw new InvalidOperationException(
                "Host input must contain text or at least one attachment.");
        }

        return new MultimodalMessage(
            Guid.NewGuid().ToString("N"),
            MessageRole.User,
            parts,
            DateTimeOffset.UtcNow,
            input.Name);
    }

    public AgentRunRequest ToRunRequest(AgentHostTurnInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return new AgentRunRequest(
            input.SessionId,
            ToUserMessage(input),
            input.ThreadId,
            input.Metadata);
    }

    public ApprovalResumeRequest ToApprovalResumeRequest(AgentHostApprovalResumeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        MultimodalMessage? userMessage = null;
        if (!string.IsNullOrWhiteSpace(input.Text) ||
            (input.Attachments is not null && input.Attachments.Count > 0))
        {
            userMessage = ToUserMessage(new AgentHostTurnInput(
                input.SessionId,
                input.Text,
                input.ThreadId,
                input.Name,
                input.Attachments));
        }

        return new ApprovalResumeRequest(
            input.SessionId,
            input.ThreadId,
            input.ApprovalId,
            input.Decision,
            input.Comment,
            userMessage);
    }

    private static MessagePart ToMessagePart(AgentHostAttachment attachment)
    {
        return attachment.Kind switch
        {
            AgentHostAttachmentKind.Text => new TextMessagePart(
                RequireText(attachment)),
            AgentHostAttachmentKind.Image when attachment.Data is not null => new ImageMessagePart(
                attachment.MimeType ?? "image/png",
                attachment.Data,
                attachment.Name),
            AgentHostAttachmentKind.Image => new FileReferenceMessagePart(
                RequireUri(attachment),
                attachment.Text ?? attachment.Name),
            AgentHostAttachmentKind.File or AgentHostAttachmentKind.Uri => new FileReferenceMessagePart(
                RequireUri(attachment),
                attachment.Text ?? attachment.Name),
            AgentHostAttachmentKind.Artifact => new ArtifactMessagePart(
                attachment.Artifact ?? throw new InvalidOperationException("Artifact attachment requires Artifact."),
                attachment.Text ?? attachment.Name),
            AgentHostAttachmentKind.StructuredData => new StructuredDataMessagePart(
                attachment.MimeType ?? "application/json",
                RequireText(attachment)),
            AgentHostAttachmentKind.Audio or AgentHostAttachmentKind.Video or AgentHostAttachmentKind.Binary
                when attachment.Data is not null => new BinaryMessagePart(
                    attachment.MimeType ?? "application/octet-stream",
                    attachment.Data,
                    attachment.Name,
                    attachment.Text),
            AgentHostAttachmentKind.Audio or AgentHostAttachmentKind.Video or AgentHostAttachmentKind.Binary => new FileReferenceMessagePart(
                RequireUri(attachment),
                attachment.Text ?? attachment.Name),
            _ => throw new InvalidOperationException(
                $"Unsupported host attachment kind '{attachment.Kind}'.")
        };
    }

    private static string RequireText(AgentHostAttachment attachment)
    {
        if (string.IsNullOrWhiteSpace(attachment.Text))
        {
            throw new InvalidOperationException(
                $"Host attachment '{attachment.Kind}' requires text content.");
        }

        return attachment.Text;
    }

    private static string RequireUri(AgentHostAttachment attachment)
    {
        if (string.IsNullOrWhiteSpace(attachment.Uri))
        {
            throw new InvalidOperationException(
                $"Host attachment '{attachment.Kind}' requires a URI or path.");
        }

        return attachment.Uri;
    }
}
