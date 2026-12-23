using MatMail.Data;
using MatMail.Messaging;
using MatMail.Pages.Admin.Mailboxes;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Unassigned;

public class AssignModel(
    MatMailDbContext db, MailStore store, FolderService folders, MailboxService mailboxes, MailboxQuotaService quota, AccountNames names, PeopleService people,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public MailMessage? Message { get; private set; }
    public IReadOnlyList<string> Addresses { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<SelectListItem> MailboxItems { get; private set; } = Array.Empty<SelectListItem>();

    public class InputModel
    {
        public long? MailboxId { get; set; }
        public bool AddAddresses { get; set; } = true;
        public bool MoveSimilar { get; set; } = true;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        return await LoadAsync() ? Page() : this.Gone(l);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        Mailbox? target = Input.MailboxId is long id ? await db.Mailboxes.FirstOrDefaultAsync(m => m.Id == id && m.Type != MailboxType.Unassigned && m.IsActive) : null;
        if (target is null)
        {
            ModelState.AddModelError("Input.MailboxId", l["Choose a mailbox."]);
            return Page();
        }

        if (await quota.IsFullAsync(target))
        {
            ModelState.AddModelError("Input.MailboxId", l["This mailbox is full: it takes no new mail until something is deleted."]);
            return Page();
        }

        MailFolder inbox = (await folders.FindByKindAsync(target.Id, FolderKind.Inbox))!;
        var toMove = new List<long> { Id };
        List<AddressRefusal> refused = Input.AddAddresses ? await GiveAddressesAsync(target) : [];
        if (Input.AddAddresses && Input.MoveSimilar)
        {
            // What is written to an address of somebody else goes on waiting for them.
            List<string> addresses = Addresses.Except(refused.Where(r => r.IsSomebodyElses).Select(r => r.Address)).ToList();
            List<MailMessage> candidates = await db.MailMessages.WaitingToBeAssigned().Where(m => m.Id != Id && m.EnvelopeRecipients != null).Take(500).ToListAsync();
            toMove.AddRange(candidates.Where(m => RecipientsOf(m).Any(addresses.Contains)).Select(m => m.Id));
        }

        IReadOnlyList<MailMessage> moved = await store.MoveAsync(toMove, inbox.Id);
        string result = string.Format(l["Assigned to “{1}”: {0}"].Value, moved.Count, target.Name);
        if (refused.Count == 0)
        {
            this.Notify(result);
        }
        else
        {
            this.Notify($"{result}. {string.Join(' ', refused.Select(r => r.TextWithAddress(l)))}", NoticeKind.Warn);
        }

        return RedirectToPage("Index");
    }

    /// <summary>The mailbox gets the addresses the message went to. Returns those it cannot have: their next message is unassigned again.</summary>
    private async Task<List<AddressRefusal>> GiveAddressesAsync(Mailbox target)
    {
        List<string> has = await mailboxes.GetAddressesAsync(target.Id), domains = await db.Domains.Select(d => d.Name).ToListAsync();
        var refused = new List<AddressRefusal>();
        foreach (string address in Addresses.Except(has))
        {
            // As on the pages of the mailboxes: in a domain nobody has confirmed the answer says whether somebody of another company has the address.
            bool mayAsk = !domains.Contains(MailAddresses.DomainOf(address)) || await people.MayAskAboutAsync(address, HttpContext.RequestAborted);
            string? error = mayAsk ? await mailboxes.AddAddressAsync(target, address, isPrimary: false) : PeopleService.TooManyMessage;
            if (error is not null)
            {
                refused.Add(await AddressRefusal.OfAsync(names, error, address, HttpContext.RequestAborted));
            }
        }

        return refused;
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        await store.DeleteAsync(new[] { Id }, permanent: true);
        this.Notify(l["The message was deleted."].Value);
        return RedirectToPage("Index");
    }

    private async Task<bool> LoadAsync()
    {
        Message = await db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == Id && m.Folder!.Mailbox!.Type == MailboxType.Unassigned);
        if (Message is null)
        {
            return false;
        }

        Addresses = RecipientsOf(Message);
        MailboxItems = await db.Mailboxes.AsNoTracking().Where(m => m.Type != MailboxType.Unassigned && m.IsActive).OrderBy(m => m.Name)
            .Select(m => new SelectListItem(m.Name, m.Id.ToString())).ToListAsync();
        return true;
    }

    /// <summary>Whole addresses: "ann@" is a part of "joann@", and the mail of somebody else must not come along.</summary>
    private static List<string> RecipientsOf(MailMessage message)
        => (message.EnvelopeRecipients ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(MailAddresses.Normalize).Where(MailAddresses.IsValid).Distinct().ToList();
}
