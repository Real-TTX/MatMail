using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>
/// Gives an access, changes how far it goes, or takes it away. The same page for both ways: from the mailbox one chooses the person, from the person the
/// mailbox, and it goes back to where one came from.
/// </summary>
public class DelegateModel(MailboxService mailboxes, MailboxAccessService access, PeopleService people, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>"person": from the page of the person; anything else: from the mailbox. Never an address.</summary>
    [BindProperty(SupportsGet = true)]
    public string? From { get; set; }

    [BindProperty(SupportsGet = true)]
    public long MailboxId { get; set; }

    [BindProperty(SupportsGet = true)]
    public long UserId { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool FromPerson => From == "person";

    /// <summary>Both are known: an access that is there already.</summary>
    public bool IsEdit => MailboxId != 0 && UserId != 0;

    /// <summary>"Unassigned" is opened by a role; what somebody was given there before can only be taken away.</summary>
    public bool RolesDecide { get; private set; }
    public string MailboxName { get; private set; } = string.Empty;
    public string PersonName { get; private set; } = string.Empty;

    /// <summary>The people, or the mailboxes, to choose from.</summary>
    public IReadOnlyList<SelectListItem> Items { get; private set; } = [];

    /// <summary>With full control the person may have made rules that forward mail; they are switched off with it.</summary>
    public bool HasFullControl { get; private set; }

    public string Back => FromPerson ? $"/Admin/Users/Edit?id={UserId}&tab=mailboxes" : $"/Admin/Mailboxes/Access?id={MailboxId}";

    public static IReadOnlyList<(MailboxAccess Level, string Help)> Levels { get; } =
    [
        (MailboxAccess.Read, Texts.TextKey("See folders and messages.")),
        (MailboxAccess.Edit, Texts.TextKey("Also mark, move and delete messages.")),
        (MailboxAccess.Send, Texts.TextKey("Also send with the addresses of this mailbox.")),
        (MailboxAccess.Manage, Texts.TextKey("Also change folders and rules.")),
    ];

    public class InputModel
    {
        /// <summary>The person or the mailbox somebody chose.</summary>
        public long? Id { get; set; }
        public string Access { get; set; } = nameof(MailboxAccess.Send);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        (IActionResult? elsewhere, MailboxAccess? level) = await LoadAsync();
        Input.Access = (level ?? MailboxAccess.Send).ToString();
        return elsewhere ?? Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if ((await LoadAsync()).Elsewhere is { } elsewhere)
        {
            return elsewhere;
        }

        // Only somebody or something from the list: an access that is there already is changed on its own page.
        if (!IsEdit && !Items.Any(i => i.Value == Input.Id?.ToString()))
        {
            ModelState.AddModelError("Input.Id", l[FromPerson ? "Choose a mailbox." : "Choose a person."]);
            return Page();
        }

        (long mailboxId, long userId) = IsEdit ? (MailboxId, UserId) : FromPerson ? (Input.Id!.Value, UserId) : (MailboxId, Input.Id!.Value);
        MailboxAccess level = Enum.TryParse(Input.Access, out MailboxAccess wanted) && Enum.IsDefined(wanted) ? wanted : MailboxAccess.Read;
        string? error = await access.SetAccessAsync(mailboxId, userId, level, HttpContext.RequestAborted);
        if (error is not null)
        {
            ModelState.AddModelError(IsEdit ? string.Empty : "Input.Id", l[error]);
            return Page();
        }

        return Done(l["The access was saved."].Value);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if ((await LoadAsync()).Elsewhere is { } elsewhere)
        {
            return elsewhere;
        }

        return IsEdit && await access.SetAccessAsync(MailboxId, UserId, null, HttpContext.RequestAborted) is null
            ? Done(l["The access was taken away."].Value)
            : this.Gone(l);
    }

    private IActionResult Done(string notice)
    {
        this.Notify(notice);
        return FromPerson ? RedirectToPage("/Admin/Users/Edit", new { Id = UserId, Tab = "mailboxes" }) : RedirectToPage("Access", new { Id = MailboxId });
    }

    /// <summary>The names and the choices. Elsewhere: where to go when the mailbox, the person or the access is not there (any more).</summary>
    private async Task<(IActionResult? Elsewhere, MailboxAccess? Level)> LoadAsync()
    {
        if (MailboxId == 0)
        {
            return (await LoadPersonAsync() ? null : this.Gone(l), null);
        }

        if (await mailboxes.GetAsync(MailboxId, HttpContext.RequestAborted) is not { } mailbox || (!IsEdit && mailbox.Type == MailboxType.Unassigned))
        {
            return (this.Gone(l), null);
        }

        (MailboxName, RolesDecide) = (MailboxText.Name(mailbox.Name, mailbox.Type, l), mailbox.Type == MailboxType.Unassigned);
        if (!IsEdit)
        {
            Items = ItemsOf(await access.ListPeopleToPickAsync(MailboxId, HttpContext.RequestAborted));
            return (null, null);
        }

        MailboxPerson? person = (await access.ListPeopleAsync(MailboxId, HttpContext.RequestAborted)).FirstOrDefault(p => p.UserId == UserId && p.Reason == AccessReason.Given);
        if (person is null)
        {
            return (this.Gone(l), null);
        }

        (PersonName, HasFullControl) = (person.Name, person.Access == MailboxAccess.Manage);
        return (null, person.Access);
    }

    private async Task<bool> LoadPersonAsync()
    {
        string? name = (await people.GetAsync(UserId, HttpContext.RequestAborted))?.User.DisplayName ?? (await people.GetGuestAsync(UserId, HttpContext.RequestAborted))?.Name;
        if (name is null)
        {
            return false;
        }

        (PersonName, From) = (name, "person");
        Items = ItemsOf(await access.ListMailboxesToPickAsync(UserId, HttpContext.RequestAborted));
        return true;
    }

    private List<SelectListItem> ItemsOf(IReadOnlyList<PickItem> items)
        => items.Select(i => new SelectListItem($"{i.Name}{(i.Detail is null ? null : $" · {i.Detail}")}{(i.IsGuest ? $" ({l["Guest"].Value})" : null)}", i.Id.ToString())).ToList();
}
