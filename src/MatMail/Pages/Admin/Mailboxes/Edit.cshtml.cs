using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

public class EditModel(
    MatMailDbContext db, MailboxService mailboxes, MailboxAccessService access, MailboxUsageService usageService, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>The new owner somebody said yes to: they get all messages, so the page asks first.</summary>
    [BindProperty]
    public long? HandOverTo { get; set; }

    /// <summary>The name of the new owner while the page asks.</summary>
    public string? AsksFor { get; private set; }

    /// <summary>What the mailbox holds (existing mailboxes only) and where.</summary>
    public MailboxUsage Usage { get; private set; } = MailboxUsage.Empty;

    /// <summary>The limit as it is stored (the form shows what was typed).</summary>
    public long? QuotaBytesStored { get; private set; }
    public IReadOnlyList<FolderUsage> FolderUsages { get; private set; } = Array.Empty<FolderUsage>();
    public string TypeText { get; private set; } = string.Empty;
    public IReadOnlyList<SelectListItem> UserItems { get; private set; } = Array.Empty<SelectListItem>();

    public IReadOnlyList<SelectListItem> TypeItems => new[]
    {
        new SelectListItem(l["Personal mailbox of a user"].Value, nameof(MailboxType.Personal)),
        new SelectListItem(l["Shared mailbox (public folder)"].Value, nameof(MailboxType.Shared)),
    };

    public class InputModel
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = nameof(MailboxType.Personal);
        public long? OwnerUserId { get; set; }
        public string? Description { get; set; }
        public bool IsActive { get; set; } = true;

        /// <summary>The storage limit in gigabytes (a decimal number); empty = no limit.</summary>
        public decimal? QuotaGb { get; set; }
    }

    private IReadOnlyList<PickItem> _possibleOwners = [];

    private const decimal BytesPerGb = 1024m * 1024m * 1024m;

    /// <summary>The limit in bytes (at least a megabyte, so that "0" is not a mailbox that takes nothing); null = none.</summary>
    private long? QuotaBytes => Input.QuotaGb is decimal gb and > 0 ? (long)Math.Max(1024m * 1024m, Math.Round(gb * BytesPerGb)) : null;

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadListsAsync();
        if (!IsEdit)
        {
            return Page();
        }

        Mailbox? mailbox = await db.Mailboxes.AsNoTracking().FirstOrDefaultAsync(m => m.Id == Id && m.Type != MailboxType.Unassigned);
        if (mailbox is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Name = mailbox.Name,
            Type = mailbox.Type.ToString(),
            OwnerUserId = mailbox.OwnerUserId,
            Description = mailbox.Description,
            IsActive = mailbox.IsActive,
            QuotaGb = mailbox.QuotaBytes is long quota ? Math.Round(quota / BytesPerGb, 2) : null,
        };
        TypeText = TypeLabel(mailbox.Type);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadListsAsync();
        string name = Input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            ModelState.AddModelError("Input.Name", l["Name is required."]);
        }

        Mailbox? mailbox = null;
        if (IsEdit)
        {
            mailbox = await db.Mailboxes.FirstOrDefaultAsync(m => m.Id == Id && m.Type != MailboxType.Unassigned);
            if (mailbox is null)
            {
                return NotFound();
            }

            TypeText = TypeLabel(mailbox.Type);
        }

        MailboxType type = mailbox?.Type ?? (Input.Type == nameof(MailboxType.Shared) ? MailboxType.Shared : MailboxType.Personal);
        long? ownerId = type == MailboxType.Personal ? Input.OwnerUserId : null;
        if (type == MailboxType.Personal && ownerId is null)
        {
            ModelState.AddModelError("Input.OwnerUserId", l["A personal mailbox needs an owner."]);
        }

        if (Input.QuotaGb is decimal limit && (limit < 0 || limit > 100000))
        {
            ModelState.AddModelError("Input.QuotaGb", l["The limit must be between 0 and 100000 gigabytes (empty: no limit)."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (mailbox is null)
        {
            Mailbox? created;
            if (ownerId is long person)
            {
                (long? id, string? error) = await mailboxes.CreatePersonalAsync(name, person, null);
                if (id is null)
                {
                    ModelState.AddModelError("Input.OwnerUserId", l[error!]);
                    return Page();
                }

                created = await db.Mailboxes.FirstAsync(m => m.Id == id);
            }
            else
            {
                created = await mailboxes.CreateMailboxAsync(name, type, null);
            }

            created.Description = Clean(Input.Description);
            created.IsActive = Input.IsActive;
            created.QuotaBytes = QuotaBytes;
            await db.SaveChangesAsync();

            this.Notify(l["The mailbox was created. Add its addresses now."].Value);
            return RedirectToPage("Addresses", new { created.Id });
        }

        if (ownerId != mailbox.OwnerUserId)
        {
            if (HandOverTo != ownerId)
            {
                AsksFor = _possibleOwners.FirstOrDefault(p => p.Id == ownerId)?.Name;
                if (AsksFor is null)
                {
                    // Not one of the list: they got a mailbox while the form was open, or they do not belong here (any more).
                    ModelState.AddModelError("Input.OwnerUserId", l[await mailboxes.CheckOwnerAsync(ownerId!.Value, mailbox.TenantId) ?? MailboxService.NotInCompany]);
                }

                return Page();
            }

            string? refused = await mailboxes.SetOwnerAsync(Id, ownerId);
            if (refused is not null)
            {
                ModelState.AddModelError("Input.OwnerUserId", l[refused]);
                return Page();
            }
        }

        mailbox.Name = name;
        mailbox.Description = Clean(Input.Description);
        mailbox.IsActive = Input.IsActive;
        mailbox.QuotaBytes = QuotaBytes;
        await db.SaveChangesAsync();

        this.Notify(l["The mailbox was saved."].Value);
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        // Folders, messages, addresses and delegations go with it (cascading deletes in the database).
        int deleted = await db.Mailboxes.Where(m => m.Id == Id && m.Type != MailboxType.Unassigned).ExecuteDeleteAsync();
        if (deleted == 0)
        {
            return NotFound();
        }

        this.Notify(l["The mailbox was deleted."].Value);
        return RedirectToPage("Index");
    }

    private string TypeLabel(MailboxType type) => type == MailboxType.Shared ? l["Shared mailbox (public folder)"].Value : l["Personal mailbox of a user"].Value;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task LoadListsAsync()
    {
        _possibleOwners = await access.ListPeopleToPickAsync(null, HttpContext.RequestAborted);
        if (IsEdit && (await access.ListPeopleAsync(Id, HttpContext.RequestAborted)).FirstOrDefault(p => p.Reason == AccessReason.Own) is { } owner)
        {
            // The owner of today is not among those without a mailbox; without them the field would show a number.
            _possibleOwners = [new PickItem(owner.UserId, owner.Name, owner.AccountName, owner.IsGuest), .. _possibleOwners];
        }

        UserItems = _possibleOwners
            .Select(p => new SelectListItem(p.IsGuest ? $"{p.Name} ({p.Detail}, {l["Guest"].Value})" : $"{p.Name} ({p.Detail})", p.Id.ToString())).ToList();

        if (IsEdit)
        {
            Usage = await usageService.GetAsync(Id);
            FolderUsages = await usageService.GetFoldersAsync(Id);
            QuotaBytesStored = await db.Mailboxes.AsNoTracking().Where(m => m.Id == Id).Select(m => m.QuotaBytes).FirstOrDefaultAsync();
        }
    }
}
