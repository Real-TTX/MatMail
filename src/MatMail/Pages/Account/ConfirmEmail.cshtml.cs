using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// Where the link in the mail leads (<see cref="AccountService.RequestEmailAsync"/>). Opening it only asks – mail scanners open links, too –, the button says
/// yes. Whoever is not signed in does that first; the address of the page, with the link in it, waits meanwhile.
/// </summary>
public class ConfirmEmailModel(AccountService account, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true, Name = "token")]
    public string? Token { get; set; }

    /// <summary>The address the link is about; null: the link is not good any more.</summary>
    public string? Address { get; private set; }

    /// <summary>Mail programs that sign in with the address of now stop working. That of the own mailbox goes on.</summary>
    public bool OldAddressIsUsed { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Address = await account.AddressOfLinkAsync(Token);
        if (Address is null)
        {
            return await DoneAsync() ?? Page();
        }

        AccountView me = await account.GetAsync();
        OldAddressIsUsed = me.Email is not null && me.Email != Address && !me.EmailIsOwnMailbox;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await account.ConfirmEmailAsync(Token);   // it says "no longer valid" to the second click, too, so it is asked what counts now
        return await DoneAsync() ?? Page();
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        await account.CancelEmailAsync();
        return Redirect("/Account");
    }

    /// <summary>The address counts, since now or since an earlier click, which is no mistake. Null: it does not, the link is not good any more.</summary>
    private async Task<IActionResult?> DoneAsync()
    {
        if (await account.AddressTakenByLinkAsync(Token) is not { } address)
        {
            return null;
        }

        this.Notify(string.Format(l["You sign in with {0} now."].Value, address));
        return Redirect("/Account");
    }
}
