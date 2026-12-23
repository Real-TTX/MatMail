using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Users;

/// <summary>Somebody of another company who works here too: their roles and mailboxes in this one. The account itself is not ours.</summary>
public class GuestModel(
    PeopleService people, MembershipService memberships, MailboxAccessService access, CurrentUser current, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    [BindProperty]
    public long[] RoleIds { get; set; } = [];

    [BindProperty]
    public bool DeleteMailbox { get; set; }

    public GuestDetails Guest { get; private set; } = null!;
    public IReadOnlyList<RoleChoice> Roles { get; private set; } = [];
    public PersonMailboxes? Mailboxes { get; private set; }

    /// <summary>They administer more here than whoever looks: the page shows them and changes nothing.</summary>
    public bool IsFixed { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        RoleIds = Guest.RoleIds.ToArray();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string? error = await memberships.SetMemberRolesAsync(Id, RoleIds);
        if (error is not null)
        {
            ModelState.AddModelError(string.Empty, l[error].Value);
            return Page();
        }

        this.Notify(string.Format(l["{0} was saved."].Value, Guest.Name));
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostRemoveAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string? error = await memberships.RemoveAsync(Id, DeleteMailbox);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(string.Format(l["{0} no longer works in this company."].Value, Guest.Name));
        return RedirectToPage("Index");
    }

    private async Task<bool> LoadAsync()
    {
        if (await people.GetGuestAsync(Id, HttpContext.RequestAborted) is not { } guest)
        {
            return false;
        }

        Guest = guest;
        IsFixed = await memberships.HasMoreRightsAsync(Id, HttpContext.RequestAborted);
        Roles = await people.ListRolesAsync(HttpContext.RequestAborted);
        Mailboxes = !current.Can(Permissions.MailboxesManage) ? null
            : new PersonMailboxes(Id, guest.Name, guest.Mailbox, true, await access.ListForPersonAsync(Id, HttpContext.RequestAborted));
        return true;
    }
}
