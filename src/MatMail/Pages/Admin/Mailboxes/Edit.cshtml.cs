using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>Creates a mailbox with its first address, or changes the general data of one.</summary>
public class EditModel(
    MailboxService mailboxes, MailboxAccessService access, MailboxUsageService usageService, AccountNames names, PeopleService people, CurrentUser current,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    /// <summary>A new mailbox: the person it is for, when somebody comes from their page or makes their own.</summary>
    [BindProperty(SupportsGet = true)]
    public long? Owner { get; set; }

    /// <summary>Whoever comes from a person goes back to them, and only somebody who may open their page can come from there.</summary>
    public long? BackTo => Owner is not null && OwnerName is not null && current.Can(Permissions.UsersManage) ? Owner : null;

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;

    /// <summary>The new owner somebody said yes to: they get all messages, so the page asks first.</summary>
    [BindProperty]
    public long? HandOverTo { get; set; }

    /// <summary>The name of the new owner while the page asks.</summary>
    public string? AsksFor { get; private set; }

    /// <summary>Somebody of this company signs in with an address of the mailbox: they need another e-mail before anybody else can have it.</summary>
    public PersonName? Holder { get; private set; }
    public bool CanOpenHolder => current.Can(Permissions.UsersManage);

    public MailboxType Type { get; private set; } = MailboxType.Shared;
    public string? Address { get; private set; }
    public string? OwnerName { get; private set; }

    /// <summary>What the mailbox holds (existing mailboxes only) and where.</summary>
    public MailboxUsage Usage { get; private set; } = MailboxUsage.Empty;

    /// <summary>The limit as it is stored (the form shows what was typed).</summary>
    public long? QuotaBytesStored { get; private set; }
    public IReadOnlyList<FolderUsage> FolderUsages { get; private set; } = [];
    public IReadOnlyList<SelectListItem> OwnerItems { get; private set; } = [];

    /// <summary>A mailbox gets its address in one of them; without any it has none yet.</summary>
    public IReadOnlyList<string> Domains { get; private set; } = [];
    public bool CanAddDomain => current.Can(Permissions.DomainsManage);

    public class InputModel
    {
        public string? Name { get; set; }

        /// <summary>A new mailbox only: its first address.</summary>
        public string? Address { get; set; }
        public string Type { get; set; } = nameof(MailboxType.Shared);
        public long? OwnerUserId { get; set; }
        public string? Description { get; set; }
        public bool IsActive { get; set; } = true;

        /// <summary>The storage limit in gigabytes (a decimal number); empty = no limit.</summary>
        public decimal? QuotaGb { get; set; }
    }

    private IReadOnlyList<PickItem> _possibleOwners = [];
    private Mailbox? _mailbox;

    private const decimal BytesPerGb = 1024m * 1024m * 1024m;

    /// <summary>The limit in bytes (at least a megabyte, so that "0" is not a mailbox that takes nothing); null = none.</summary>
    private long? QuotaBytes => Input.QuotaGb is decimal gb and > 0 ? (long)Math.Max(1024m * 1024m, Math.Round(gb * BytesPerGb)) : null;

    private MailboxInput General => new(Input.Name ?? string.Empty, Input.Description, Input.IsActive, QuotaBytes);

    public async Task<IActionResult> OnGetAsync()
    {
        if (await LoadAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        if (_mailbox is { } mailbox)
        {
            Input = new InputModel
            {
                Name = mailbox.Name,
                Type = mailbox.Type.ToString(),
                OwnerUserId = mailbox.OwnerUserId,
                Description = mailbox.Description,
                IsActive = mailbox.IsActive,
                QuotaGb = mailbox.QuotaBytes is long quota ? Math.Round(quota / BytesPerGb, 2) : null,
            };
        }
        else if (_possibleOwners.FirstOrDefault(p => p.Id == Owner) is { } person)
        {
            Input = new InputModel { Name = person.Name, Type = nameof(MailboxType.Personal), OwnerUserId = person.Id, Address = Proposal(person.Detail) };
        }

        return Page();
    }

    /// <summary>The name somebody signs in with, when a mailbox here can have it as its address.</summary>
    private string? Proposal(string? accountName) => accountName is not null && Domains.Contains(MailAddresses.DomainOf(accountName)) ? accountName : null;

    public async Task<IActionResult> OnPostAsync()
    {
        if (await LoadAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        if (MailboxService.NameErrorOf(Input.Name) is { } wrongName)
        {
            ModelState.AddModelError("Input.Name", l[wrongName]);
        }

        if (Input.QuotaGb is < 0 or > 100000)
        {
            ModelState.AddModelError("Input.QuotaGb", l["The limit must be between 0 and 100000 gigabytes (empty: no limit)."]);
        }

        return _mailbox is { } mailbox ? await ChangeAsync(mailbox.OwnerUserId) : await CreateAsync();
    }

    private async Task<IActionResult> CreateAsync()
    {
        Type = Input.Type == nameof(MailboxType.Personal) ? MailboxType.Personal : MailboxType.Shared;
        long? owner = Type == MailboxType.Personal ? Input.OwnerUserId : null;
        if (Type == MailboxType.Personal && owner is null)
        {
            ModelState.AddModelError("Input.OwnerUserId", l["Choose the person it belongs to."]);
        }

        // Without a domain it can have none; mail then comes in through an external account.
        string? address = Domains.Count == 0 ? null : Input.Address?.Trim();
        if (address?.Length == 0 || (address is null && Domains.Count > 0))
        {
            ModelState.AddModelError("Input.Address", l[UserService.EmailMissing]);
        }

        // The answer says whether somebody has the address, also somebody of another company.
        if (ModelState.IsValid && address is not null && !await people.MayAskAboutAsync(address, HttpContext.RequestAborted))
        {
            ModelState.AddModelError("Input.Address", l[PeopleService.TooManyMessage]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        (long? id, string? error) = owner is long person
            ? await mailboxes.CreatePersonalAsync(Input.Name!, person, address, HttpContext.RequestAborted)
            : address is null ? ((await mailboxes.CreateMailboxAsync(Input.Name!, MailboxType.Shared, null)).Id, null)
            : await mailboxes.CreateSharedAsync(Input.Name!, address, HttpContext.RequestAborted);
        if (id is null)
        {
            return await RefuseAsync(error is MailboxService.HasMailbox or MailboxService.NotInCompany ? "Input.OwnerUserId" : "Input.Address", error!, address);
        }

        await mailboxes.SaveAsync(id.Value, General, HttpContext.RequestAborted);
        this.Notify(l["The mailbox was created."].Value);
        return BackTo is not null && BackTo == owner
            ? RedirectToPage("/Admin/Users/Edit", new { Id = owner, Tab = "mailboxes" })
            : RedirectToPage("Access", new { id });
    }

    /// <param name="before">The owner of today; none when somebody has left.</param>
    private async Task<IActionResult> ChangeAsync(long? before)
    {
        long? owner = Type == MailboxType.Personal ? Input.OwnerUserId : null;
        if (Type == MailboxType.Personal && owner is null && before is not null)
        {
            ModelState.AddModelError("Input.OwnerUserId", l["Choose the person it belongs to."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (owner is long next && next != before)
        {
            // What cannot be is said before the question. Not one of the list: they got a mailbox while the form was open, or do not belong here (any more).
            string? name = _possibleOwners.FirstOrDefault(p => p.Id == next)?.Name;
            (string? wrong, string? address) = await mailboxes.CheckNewOwnerAsync(_mailbox!, next, HttpContext.RequestAborted);
            if (wrong is not null || name is null)
            {
                return await RefuseAsync("Input.OwnerUserId", wrong ?? MailboxService.NotInCompany, address);
            }

            if (HandOverTo != next)
            {
                AsksFor = name;
                return Page();
            }

            if (await mailboxes.SetOwnerAsync(Id, next) is { } refused)
            {
                return await RefuseAsync("Input.OwnerUserId", refused, null);
            }
        }

        await mailboxes.SaveAsync(Id, General, HttpContext.RequestAborted);
        this.Notify(l["The mailbox was saved."].Value);
        return RedirectToPage("Index");
    }

    private async Task<IActionResult> RefuseAsync(string field, string error, string? address)
    {
        AddressRefusal refusal = await AddressRefusal.OfAsync(names, error, address, HttpContext.RequestAborted);
        Holder = refusal.Holder;
        ModelState.AddModelError(field, refusal.Text(l));
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await mailboxes.DeleteAsync(Id, HttpContext.RequestAborted))
        {
            return this.Gone(l);
        }

        this.Notify(l["The mailbox was deleted."].Value);
        return RedirectToPage("Index");
    }

    /// <summary>What both ways need. Returns where to go instead when the mailbox is not there, or the person cannot have one.</summary>
    private async Task<IActionResult?> LoadAsync()
    {
        _possibleOwners = await access.ListPeopleToPickAsync(null, HttpContext.RequestAborted);
        if (!IsEdit)
        {
            Domains = await mailboxes.ListDomainsAsync(HttpContext.RequestAborted);
            OwnerItems = Items(_possibleOwners);
            OwnerName = _possibleOwners.FirstOrDefault(p => p.Id == Owner)?.Name;
            return Owner is long person && OwnerName is null ? await CannotOwnAsync(person) : null;
        }

        _mailbox = await mailboxes.GetAsync(Id, HttpContext.RequestAborted);
        if (_mailbox is null || _mailbox.Type == MailboxType.Unassigned)
        {
            return this.Gone(l);
        }

        (Type, QuotaBytesStored) = (_mailbox.Type, _mailbox.QuotaBytes);
        Address = (await mailboxes.GetMainAddressesAsync([Id], HttpContext.RequestAborted)).GetValueOrDefault(Id);
        Usage = await usageService.GetAsync(Id, HttpContext.RequestAborted);
        FolderUsages = await usageService.GetFoldersAsync(Id, HttpContext.RequestAborted);
        if ((await access.ListPeopleAsync(Id, HttpContext.RequestAborted)).FirstOrDefault(p => p.Reason == AccessReason.Own) is { } owner)
        {
            // The owner of today is not among those without a mailbox; without them the field would show a number.
            _possibleOwners = [new PickItem(owner.UserId, owner.Name, owner.AccountName, owner.IsGuest), .. _possibleOwners];
        }

        OwnerItems = Items(_possibleOwners);
        return null;
    }

    private async Task<IActionResult> CannotOwnAsync(long person)
    {
        this.Notify(l[await mailboxes.CheckOwnerAsync(person, current.TenantId ?? 0, HttpContext.RequestAborted) ?? MailboxService.NotInCompany].Value, NoticeKind.Warn);
        return RedirectToPage("Index");
    }

    private List<SelectListItem> Items(IReadOnlyList<PickItem> people)
        => people.Select(p => new SelectListItem($"{p.Name} · {p.Detail}{(p.IsGuest ? $" ({l["Guest"].Value})" : null)}", p.Id.ToString())).ToList();
}
