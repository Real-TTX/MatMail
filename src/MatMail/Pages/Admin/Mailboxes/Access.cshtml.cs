using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>Who can open a mailbox, how far it goes and why.</summary>
public class AccessModel(MailboxService mailboxes, MailboxAccessService access, CurrentUser current, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    public string MailboxName { get; private set; } = string.Empty;
    public MailboxType Type { get; private set; }
    public string? Address { get; private set; }
    public IReadOnlyList<MailboxPerson> People { get; private set; } = [];

    /// <summary>Switched off: the access stays as it is, but nobody can open it.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Roles decide about "Unassigned"; there is nothing to give.</summary>
    public bool CanGive => Type != MailboxType.Unassigned;

    /// <summary>A shared mailbox of the own company that the administrator cannot open: they made it, and wonder where it is.</summary>
    public bool LocksMeOut => Type == MailboxType.Shared && IsActive && !current.IsInForeignCompany && People.All(p => p.UserId != current.UserId);

    /// <summary>Where a row leads: a given access is changed (for "Unassigned", from before, only taken away), the owner has their own page, a role is only told.</summary>
    public string? PageOf(MailboxPerson person) => person.Reason switch
    {
        AccessReason.Given => $"/Admin/Mailboxes/Delegate?mailboxId={Id}&userId={person.UserId}",
        _ when current.Can(Permissions.UsersManage) => $"/Admin/Users/Edit?id={person.UserId}",
        _ => null,
    };

    public async Task<IActionResult> OnGetAsync()
    {
        if (await mailboxes.GetAsync(Id, HttpContext.RequestAborted) is not { } mailbox)
        {
            return this.Gone(l);
        }

        (MailboxName, Type, IsActive) = (MailboxText.Name(mailbox.Name, mailbox.Type, l), mailbox.Type, mailbox.IsActive);
        Address = (await mailboxes.GetMainAddressesAsync([Id], HttpContext.RequestAborted)).GetValueOrDefault(Id);
        People = await access.ListPeopleAsync(Id, HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>The administrator gives themselves access, like to anybody else: it stands in the list and in the log.</summary>
    public async Task<IActionResult> OnPostGiveMeAsync()
    {
        string? error = await access.SetAccessAsync(Id, current.UserId ?? 0, MailboxAccess.Send, HttpContext.RequestAborted);
        this.Notify(l[error ?? "The access was saved."].Value, error is null ? NoticeKind.Ok : NoticeKind.Warn);
        return RedirectToPage(new { Id });
    }
}
