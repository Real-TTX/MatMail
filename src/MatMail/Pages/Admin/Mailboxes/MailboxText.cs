using MatMail.Data;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>The words for a mailbox on its pages and in the lists.</summary>
public static class MailboxText
{
    public static string Kind(MailboxType type, IStringLocalizer l) => type switch
    {
        MailboxType.Personal => l["Personal"].Value,
        MailboxType.Shared => l["Shared"].Value,
        _ => l["Unassigned"].Value,
    };

    /// <summary>"Unassigned" is stored in English; every other name is what somebody called it.</summary>
    public static string Name(string name, MailboxType type, IStringLocalizer l) => type == MailboxType.Unassigned ? l["Unassigned"].Value : name;

    /// <summary>The line below the name, the same on every tab: what it is and where mail for it goes.</summary>
    public static string? Line(MailboxType type, string? address, IStringLocalizer l)
        => type == MailboxType.Unassigned ? null : $"{Kind(type, l)} · {address ?? l["No address"].Value}";

    /// <summary>The name of a folder as the mail client shows it.</summary>
    public static string Folder(FolderKind kind, string path, IStringLocalizer l) => kind switch
    {
        FolderKind.Inbox => l["Inbox"].Value,
        FolderKind.Drafts => l["Drafts"].Value,
        FolderKind.Sent => l["Sent"].Value,
        FolderKind.Junk => l["Spam"].Value,
        FolderKind.Trash => l["Trash"].Value,
        FolderKind.Archive => l["Archive"].Value,
        _ => path,
    };
}
