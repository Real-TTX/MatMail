using MatMail.Configuration;
using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Domains;

public class EditModel(MatMailDbContext db, DomainService domains, AppConfig config, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>A platform administrator still has to say that the domain belongs to the company.</summary>
    public bool Waits { get; private set; }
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
        await LoadListsAsync();
        if (!IsEdit)
        {
            return Page();
        }

        Domain? domain = await db.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Id == Id);
        if (domain is null)
        {
            return NotFound();
        }

        Input = new InputModel { Name = domain.Name, IsActive = domain.IsActive, CatchAllMailboxId = domain.CatchAllMailboxId, Notes = domain.Notes };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadListsAsync();
        if (IsEdit && !await db.Domains.AnyAsync(d => d.Id == Id))
        {
            return NotFound();
        }

        (long? id, string? error) = await domains.SaveAsync(
            IsEdit ? Id : null,
            new DomainInput { Name = Input.Name, IsActive = Input.IsActive, CatchAllMailboxId = Input.CatchAllMailboxId, Notes = Input.Notes });
        if (id is null)
        {
            ModelState.AddModelError(error == MailboxService.NoMailbox ? "Input.CatchAllMailboxId" : "Input.Name", l[error!]);
            return Page();
        }

        this.Notify(l[IsEdit ? "The domain was saved." : "The domain was created."].Value);
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await db.Domains.AnyAsync(d => d.Id == Id))
        {
            return NotFound();
        }

        string? error = await domains.DeleteAsync(Id);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(l["The domain was deleted."].Value);
        return RedirectToPage("Index");
    }

    private async Task LoadListsAsync()
    {
        MailboxItems = await db.Mailboxes.AsNoTracking()
            .Where(m => m.Type != MailboxType.Unassigned)
            .OrderBy(m => m.Name)
            .Select(m => new SelectListItem(m.Name, m.Id.ToString()))
            .ToListAsync();

        if (IsEdit)
        {
            Waits = await db.Domains.AnyAsync(d => d.Id == Id && d.VerifiedDate == null);
        }
    }
}
