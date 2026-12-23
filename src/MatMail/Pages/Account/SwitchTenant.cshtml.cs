using System.Security.Claims;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// Changes the tenant a session works in. Who may enter which tenant decides <see cref="SignInService.SwitchTenantAsync"/> alone. Afterwards the browser
/// goes to the address it asks for, if the person may use that page in the tenant that is open then, else to the start page. A script that asks for
/// JSON gets 204, or 409 when nothing was switched.
/// </summary>
public class SwitchTenantModel(SignInService signIn, IStringLocalizer<SharedResource> l) : PageModel
{
    public IActionResult OnGet() => Redirect("/");

    public async Task<IActionResult> OnPostAsync(long tenantId, string? returnUrl)
    {
        bool switched = false;
        SessionSnapshot? now = null;
        if (Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid token))
        {
            switched = await signIn.SwitchTenantAsync(token, tenantId);
            now = await signIn.LoadSnapshotAsync(token, touch: false);
        }

        if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(switched ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict);
        }

        if (switched)
        {
            this.Notify(string.Format(l["You are in {0} now."].Value, now?.TenantName));
        }
        else
        {
            this.Notify(l[MembershipService.CannotBeOpened].Value, NoticeKind.Warn);
        }

        return LocalRedirect(now is not null && Url.IsLocalUrl(returnUrl) ? WayBack(now, returnUrl) : "/");
    }

    /// <summary>The address the browser goes to, the way the server will see it: without dots, and escaped, because a header takes nothing else.</summary>
    private static string WayBack(SessionSnapshot open, string returnUrl)
        => Uri.TryCreate(new Uri("http://localhost"), returnUrl, out Uri? address) && address.Host == "localhost" && MayOpen(open, PathString.FromUriComponent(address))
            ? address.PathAndQuery + address.Fragment
            : "/";

    /// <summary>
    /// Whether an address of this site is a page the person can use in the tenant that is open now. The pages decide for themselves who may see them;
    /// this only keeps a switch from ending at "access denied", or at a page about something in the tenant that was left.
    /// </summary>
    private static bool MayOpen(SessionSnapshot open, PathString path)
    {
        if (path.StartsWithSegments("/Mail"))
        {
            return open.IsSystemAdmin || open.Permissions.Contains(Permissions.MailUse);
        }

        if (path.StartsWithSegments("/Admin", out PathString below))
        {
            return open.IsSystemAdmin || (below.Value is null or "" or "/" && TwoFactorPolicy.IsAdministrator(false, open.Permissions));
        }

        return path.StartsWithSegments("/Account") || (path.StartsWithSegments("/Platform") && open.IsSystemAdmin);
    }
}
