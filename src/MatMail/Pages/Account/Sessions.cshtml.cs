using System.Security.Claims;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

public class SessionsModel(AccountService account, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<SessionRow> Sessions { get; private set; } = [];
    public Guid CurrentToken => Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid token) ? token : Guid.Empty;

    public async Task OnGetAsync() => Sessions = await account.ListSessionsAsync();

    public async Task<IActionResult> OnPostRevokeAsync(Guid token)
    {
        if (await account.EndSessionAsync(token))
        {
            this.Notify(l["The session was ended."].Value);
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRevokeOthersAsync()
    {
        await account.EndOtherSessionsAsync(CurrentToken);
        this.Notify(l["All other sessions were ended."].Value);
        return RedirectToPage();
    }
}
