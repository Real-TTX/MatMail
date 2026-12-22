using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

public class AddressModel(MatMailDbContext db, MailboxService mailboxes, AccountNames names, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long MailboxId { get; set; }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;
    public bool CanRegisterDomain => currentUser.Can(Permissions.DomainsManage);
    public IReadOnlyList<SelectListItem> AccountItems { get; private set; } = Array.Empty<SelectListItem>();

    public class InputModel
    {
        public string Address { get; set; } = string.Empty;
        public bool IsPrimary { get; set; }
        public bool CanSend { get; set; } = true;
        public long? SendAccountId { get; set; }
        public bool RegisterDomain { get; set; } = true;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadListsAsync();
        if (!IsEdit)
        {
            Input.IsPrimary = !await db.MailboxAliases.AnyAsync(a => a.MailboxId == MailboxId);
            return await MailboxExistsAsync() ? Page() : NotFound();
        }

        MailboxAlias? alias = await db.MailboxAliases.AsNoTracking().FirstOrDefaultAsync(a => a.Id == Id && a.MailboxId == MailboxId);
        if (alias is null)
        {
            return NotFound();
        }

        Input = new InputModel { Address = alias.Address, IsPrimary = alias.IsPrimary, CanSend = alias.CanSend, SendAccountId = alias.SendAccountId, RegisterDomain = false };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadListsAsync();
        Mailbox? mailbox = await db.Mailboxes.FirstOrDefaultAsync(m => m.Id == MailboxId && m.Type != MailboxType.Unassigned);
        if (mailbox is null)
        {
            return NotFound();
        }

        if (Input.SendAccountId is long accountId && !AccountItems.Any(a => a.Value == accountId.ToString()))
        {
            ModelState.AddModelError("Input.SendAccountId", l["The account does not exist."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (IsEdit && !await db.MailboxAliases.AnyAsync(a => a.Id == Id && a.MailboxId == MailboxId))
        {
            return NotFound();
        }

        bool registerDomain = CanRegisterDomain && Input.RegisterDomain;
        string? error = IsEdit
            ? await mailboxes.ChangeAddressAsync(MailboxId, Id, new AddressInput(Input.Address, Input.IsPrimary, Input.CanSend, Input.SendAccountId, registerDomain))
            : await mailboxes.AddAddressAsync(mailbox, Input.Address, Input.IsPrimary, Input.CanSend, Input.SendAccountId, registerDomain);
        if (error is not null)
        {
            ModelState.AddModelError("Input.Address", await ExplainAsync(error));
            return Page();
        }

        this.Notify(l[IsEdit ? "The address was saved." : "The address was added."].Value);
        return RedirectToPage("Addresses", new { Id = MailboxId });
    }

    /// <summary>Who signs in with the address is only told about somebody of this company.</summary>
    private async Task<string> ExplainAsync(string error)
    {
        PersonName? holder = error == AccountNames.AddressSignsIn ? await names.HolderHereAsync(Input.Address) : null;
        return holder is null ? l[error].Value : string.Format(l["{0} signs in with this address. Enter another e-mail there first."].Value, holder.Name);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await mailboxes.DeleteAddressAsync(MailboxId, Id))
        {
            return NotFound();
        }

        this.Notify(l["The address was removed."].Value);
        return RedirectToPage("Addresses", new { Id = MailboxId });
    }

    private Task<bool> MailboxExistsAsync() => db.Mailboxes.AnyAsync(m => m.Id == MailboxId && m.Type != MailboxType.Unassigned);

    private async Task LoadListsAsync()
    {
        AccountItems = await db.MailAccounts.AsNoTracking()
            .Where(a => a.SendHost != null && a.SendHost != string.Empty)
            .OrderBy(a => a.Name)
            .Select(a => new SelectListItem(a.Name + " (" + a.Address + ")", a.Id.ToString()))
            .ToListAsync();
    }
}
