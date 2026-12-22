using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>The addresses of a mailbox.</summary>
public class AddressesModel(MailboxService mailboxes, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    public string MailboxName { get; private set; } = string.Empty;
    public MailboxType Type { get; private set; }
    public IReadOnlyList<AddressRow> Addresses { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (await mailboxes.GetAsync(Id, HttpContext.RequestAborted) is not { } mailbox || mailbox.Type == MailboxType.Unassigned)
        {
            return this.Gone(l);
        }

        (MailboxName, Type) = (mailbox.Name, mailbox.Type);
        Addresses = await mailboxes.ListAddressesAsync(Id, HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostMakePrimaryAsync(long aliasId)
    {
        if (!await mailboxes.MakePrimaryAsync(Id, aliasId, HttpContext.RequestAborted))
        {
            return this.Gone(l);
        }

        this.Notify(l["The primary address was changed."].Value);
        return RedirectToPage(new { Id });
    }
}
