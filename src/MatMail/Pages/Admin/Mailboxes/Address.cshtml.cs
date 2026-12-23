using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>Adds an address to a mailbox, or changes one.</summary>
public class AddressModel(MailboxService mailboxes, AccountNames names, PeopleService people, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long MailboxId { get; set; }

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;
    public string MailboxName { get; private set; } = string.Empty;

    /// <summary>Whoever manages the domains can register one with its first address.</summary>
    public bool CanRegisterDomain => currentUser.Can(Permissions.DomainsManage);
    public IReadOnlyList<SelectListItem> AccountItems { get; private set; } = [];

    /// <summary>The domain the examples name: the first one of the company.</summary>
    public string Domain { get; private set; } = "example.com";

    /// <summary>Somebody of this company signs in with the address: they need another e-mail first.</summary>
    public PersonName? Holder { get; private set; }
    public bool CanOpenHolder => currentUser.Can(Permissions.UsersManage);

    public class InputModel
    {
        public string? Address { get; set; }
        public bool IsPrimary { get; set; }
        public bool CanSend { get; set; } = true;
        public long? SendAccountId { get; set; }
        public bool RegisterDomain { get; set; }
    }

    private Mailbox? _mailbox;
    private IReadOnlyList<AddressRow> _addresses = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        Input = _addresses.FirstOrDefault(a => a.Id == Id) is { } address
            ? new InputModel { Address = address.Address, IsPrimary = address.IsPrimary, CanSend = address.CanSend, SendAccountId = address.SendAccountId }
            : new InputModel { IsPrimary = _addresses.Count == 0 };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        if (Input.SendAccountId is long accountId && !AccountItems.Any(a => a.Value == accountId.ToString()))
        {
            ModelState.AddModelError("Input.SendAccountId", l["The account does not exist."]);
        }

        // Another address: the answer says whether somebody has it, also somebody of another company.
        if (_addresses.FirstOrDefault(a => a.Id == Id)?.Address != MailAddresses.Normalize(Input.Address)
            && !await people.MayAskAboutAsync(Input.Address ?? string.Empty, HttpContext.RequestAborted))
        {
            ModelState.AddModelError("Input.Address", l[PeopleService.TooManyMessage]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var input = new AddressInput(Input.Address ?? string.Empty, Input.IsPrimary, Input.CanSend, Input.SendAccountId, CanRegisterDomain && Input.RegisterDomain);
        string? error = IsEdit
            ? await mailboxes.ChangeAddressAsync(MailboxId, Id, input)
            : await mailboxes.AddAddressAsync(_mailbox!, input.Address, input.IsPrimary, input.CanSend, input.SendAccountId, input.RegisterDomain);
        if (error is not null)
        {
            AddressRefusal refusal = await AddressRefusal.OfAsync(names, error, Input.Address, HttpContext.RequestAborted);
            Holder = refusal.Holder;
            ModelState.AddModelError("Input.Address", refusal.Text(l));
            return Page();
        }

        this.Notify(l[IsEdit ? "The address was saved." : "The address was added."].Value);
        return RedirectToPage("Addresses", new { Id = MailboxId });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await mailboxes.DeleteAddressAsync(MailboxId, Id))
        {
            return this.Gone(l);
        }

        this.Notify(l["The address was removed."].Value);
        return RedirectToPage("Addresses", new { Id = MailboxId });
    }

    /// <summary>False: the mailbox or the address is not there.</summary>
    private async Task<bool> LoadAsync()
    {
        _mailbox = await mailboxes.GetAsync(MailboxId, HttpContext.RequestAborted);
        if (_mailbox is null || _mailbox.Type == MailboxType.Unassigned)
        {
            return false;
        }

        MailboxName = _mailbox.Name;
        _addresses = await mailboxes.ListAddressesAsync(MailboxId, HttpContext.RequestAborted);
        AccountItems = (await mailboxes.ListSendAccountsAsync(HttpContext.RequestAborted)).Select(a => new SelectListItem($"{a.Name} ({a.Detail})", a.Id.ToString())).ToList();
        Domain = (await mailboxes.ListDomainsAsync(HttpContext.RequestAborted)).FirstOrDefault() ?? Domain;
        return !IsEdit || _addresses.Any(a => a.Id == Id);
    }
}
