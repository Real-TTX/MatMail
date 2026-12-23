using MatMail.Configuration;
using MatMail.Data;
using MatMail.Pages.Platform;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Domains;

public class EditModel(DomainService domains, AppConfig config, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>A platform administrator still has to say that the domain belongs to the company.</summary>
    public bool Waits { get; private set; }

    /// <summary>People of other companies who have an address of the domain; only a platform administrator sees them.</summary>
    public PeopleElsewhere Elsewhere { get; private set; } = new([]);
    public string Hostname => config.Server.Hostname;
    public IReadOnlyList<SelectListItem> MailboxItems { get; private set; } = Array.Empty<SelectListItem>();

    public class InputModel
    {
        public string Name { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public long? CatchAllMailboxId { get; set; }
        public string? Notes { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        Domain? domain = await LoadAsync();
        if (!IsEdit)
        {
            return Page();
        }

        if (domain is null)
        {
            return Gone();
        }

        Input = new InputModel { Name = domain.Name, IsActive = domain.IsActive, CatchAllMailboxId = domain.CatchAllMailboxId, Notes = domain.Notes };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Domain? domain = await LoadAsync();
        if (IsEdit && domain is null)
        {
            return Gone();
        }

        (long? id, string? error) = await domains.SaveAsync(
            IsEdit ? Id : null,
            new DomainInput { Name = Input.Name, IsActive = Input.IsActive, CatchAllMailboxId = Input.CatchAllMailboxId, Notes = Input.Notes });
        if (id is null)
        {
            Input.Name = domain?.Name ?? Input.Name;   // the name of a domain never changes, whatever was sent
            ModelState.AddModelError(error == MailboxService.NoMailbox ? "Input.CatchAllMailboxId" : "Input.Name", l[error!]);
            return Page();
        }

        this.Notify(l[IsEdit ? "The domain was saved." : "The domain was created."].Value);
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        string? error = await domains.DeleteAsync(Id);
        if (error == DomainService.NoDomain)
        {
            return Gone();
        }

        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(l["The domain was deleted."].Value);
        return RedirectToPage("Index");
    }

    /// <summary>What the page needs around the form. Returns the domain; null: a new one, or it is gone.</summary>
    private async Task<Domain?> LoadAsync()
    {
        MailboxItems = (await domains.CatchAllChoicesAsync(HttpContext.RequestAborted)).Select(m => new SelectListItem(m.Name, m.Id.ToString())).ToList();
        Domain? domain = IsEdit ? await domains.FindAsync(Id, HttpContext.RequestAborted) : null;
        Waits = domain is { VerifiedDate: null };
        Elsewhere = new PeopleElsewhere(domain is null ? [] : (await domains.UnconfirmedElsewhereAsync([domain.Id], HttpContext.RequestAborted))[domain.Id].ToList());
        return domain;
    }

    private IActionResult Gone()
    {
        this.Notify(l["This entry no longer exists."].Value, NoticeKind.Warn);
        return RedirectToPage("Index");
    }
}
