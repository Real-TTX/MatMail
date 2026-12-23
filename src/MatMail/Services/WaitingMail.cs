using MatMail.Data;

namespace MatMail.Services;

/// <summary>Mail that waits for something. The lists, the numbers of the dashboard and those for the platform ask here, so that none of them speaks of messages another one does not show.</summary>
public static class WaitingMail
{
    /// <summary>What somebody has to assign: the inbox of a mailbox "Unassigned". A message that was thrown away there or marked as spam is done.</summary>
    public static IQueryable<MailMessage> WaitingToBeAssigned(this IQueryable<MailMessage> messages)
        => messages.Where(m => m.Folder!.Kind == FolderKind.Inbox && m.Folder.Mailbox!.Type == MailboxType.Unassigned);

    /// <summary>What has not left yet, also what failed for good and waits for a person: the outgoing queue as it opens.</summary>
    public static IQueryable<OutboundMessage> NotSentYet(this IQueryable<OutboundMessage> messages)
        => messages.Where(o => o.Status != OutboundStatus.Sent && o.Status != OutboundStatus.Cancelled);

    /// <summary>What goes out by itself.</summary>
    public static IQueryable<OutboundMessage> WaitingToBeSent(this IQueryable<OutboundMessage> messages)
        => messages.Where(o => o.Status == OutboundStatus.Pending || o.Status == OutboundStatus.Sending);
}
