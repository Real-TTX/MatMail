using MatMail.Data;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Transfers;

/// <summary>The words of the transfer log: directions, doors and states in the language of the reader.</summary>
public sealed class TransferLabels(IStringLocalizer<SharedResource> l)
{
    public string Direction(TransferDirection direction) => direction switch
    {
        TransferDirection.Inbound => l["Incoming"].Value,
        TransferDirection.Outbound => l["Outgoing"].Value,
        _ => l["Internal"].Value,
    };

    public string DirectionIcon(TransferDirection direction) => direction switch
    {
        TransferDirection.Inbound => "arrow-down",
        TransferDirection.Outbound => "arrow-up",
        _ => "shuffle",
    };

    public string Channel(TransferChannel channel) => channel switch
    {
        TransferChannel.SmtpServer => l["Mail server (SMTP)"].Value,
        TransferChannel.SmtpSubmission => l["Mail program (SMTP)"].Value,
        TransferChannel.SmartHost => l["SMTP relay"].Value,
        TransferChannel.WebClient => l["Web client"].Value,
        TransferChannel.ProviderAccount => l["External account"].Value,
        TransferChannel.Rule => l["Mailbox rule"].Value,
        _ => l["Server"].Value,
    };

    /// <summary>Who or what is named beside the way a message took: the person, the rule, the account or the mailbox.</summary>
    public string Peer(TransferChannel channel) => channel switch
    {
        TransferChannel.SmartHost => l["Rule"].Value,
        TransferChannel.ProviderAccount => l["Account"].Value,
        TransferChannel.Rule => l["Mailbox"].Value,
        TransferChannel.SmtpSubmission or TransferChannel.WebClient => l["Person"].Value,
        _ => l["Server"].Value,
    };

    public string Status(TransferStatus status) => status switch
    {
        TransferStatus.Delivered => l["Delivered"].Value,
        TransferStatus.Queued => l["Waiting"].Value,
        TransferStatus.Deferred => l["Is tried again"].Value,
        TransferStatus.Failed => l["Failed"].Value,
        TransferStatus.Rejected => l["Rejected"].Value,
        TransferStatus.Unassigned => l["Unassigned"].Value,
        _ => l["Deleted by a rule"].Value,
    };

    public static string StatusKind(TransferStatus status) => status switch
    {
        TransferStatus.Delivered => "ok",
        TransferStatus.Queued => "info",
        TransferStatus.Deferred or TransferStatus.Unassigned => "warn",
        TransferStatus.Discarded => "muted",
        _ => "danger",
    };
}
