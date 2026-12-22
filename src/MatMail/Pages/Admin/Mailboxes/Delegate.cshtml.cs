using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

public class DelegateModel(MailboxAccessService access, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long MailboxId { get; set; }

    /// <summary>Whose access is changed; empty: a new one.</summary>
    [BindProperty(SupportsGet = true)]
    public long UserId { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => UserId != 0;
    public string UserName { get; private set; } = string.Empty;
    public IReadOnlyList<SelectListItem> UserItems { get; private set; } = Array.Empty<SelectListItem>();

    public IReadOnlyList<SelectListItem> AccessItems
        => Enum.GetValues<MailboxAccess>().Select(level => new SelectListItem(l[MailboxAccessService.LevelText(level)].Value, level.ToString())).ToList();

    public class InputModel
    {
        public long? UserId { get; set; }
        public string Access { get; set; } = nameof(MailboxAccess.Send);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        (bool found, MailboxPerson? person) = await LoadAsync();
        if (!found)
        {
            return NotFound();
        }

        if (person is not null)
        {
            Input = new InputModel { UserId = person.UserId, Access = person.Access.ToString() };
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!(await LoadAsync()).Found)
        {
            return NotFound();
        }

        if (!Enum.TryParse(Input.Access, out MailboxAccess level) || !Enum.IsDefined(level))
        {
            level = MailboxAccess.Read;
        }

        // Only somebody from the list: an access that is there already is changed on its own page.
        string? error = IsEdit || UserItems.Any(u => u.Value == Input.UserId?.ToString())
            ? await access.SetAccessAsync(MailboxId, IsEdit ? UserId : Input.UserId!.Value, level, HttpContext.RequestAborted)
            : Texts.TextKey("Select a user.");
        if (error is not null)
        {
            ModelState.AddModelError("Input.UserId", l[error]);
            return Page();
        }

        this.Notify(l["The access was saved."].Value);
        return RedirectToPage("Access", new { Id = MailboxId });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!IsEdit || !(await LoadAsync()).Found || await access.SetAccessAsync(MailboxId, UserId, null, HttpContext.RequestAborted) is not null)
        {
            return NotFound();
        }

        this.Notify(l["The access was removed."].Value);
        return RedirectToPage("Access", new { Id = MailboxId });
    }

    /// <summary>The mailbox and, on the page of an existing access, the person who has it. Not found: another tenant, "Unassigned", or somebody without a given access.</summary>
    private async Task<(bool Found, MailboxPerson? Person)> LoadAsync()
    {
        Dictionary<long, IReadOnlyList<MailboxPerson>> people = await access.ListPeopleAsync([MailboxId], HttpContext.RequestAborted);
        if (!people.TryGetValue(MailboxId, out IReadOnlyList<MailboxPerson>? ofMailbox))
        {
            return (false, null);
        }

        if (IsEdit)
        {
            MailboxPerson? person = ofMailbox.FirstOrDefault(p => p.UserId == UserId && p.Reason == AccessReason.Given);
            UserName = person?.Name ?? string.Empty;
            return (person is not null, person);
        }

        UserItems = (await access.ListPeopleToPickAsync(MailboxId, HttpContext.RequestAborted))
            .Select(p => new SelectListItem(p.IsGuest ? $"{p.Name} ({p.Detail}, {l["Guest"].Value})" : $"{p.Name} ({p.Detail})", p.Id.ToString())).ToList();
        return (true, null);
    }
}
