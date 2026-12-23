using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Administrators;

/// <summary>Who administers the platform. A platform administrator is a person of some tenant; this page only gives and takes the right.</summary>
public class IndexModel(PlatformAdminService admins, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<PlatformAdministrator> Rows { get; private set; } = Array.Empty<PlatformAdministrator>();

    public long? Self => currentUser.UserId;

    public async Task OnGetAsync() => Rows = await admins.ListAsync();

    /// <summary>Not where the button would do nothing: at least one active one stays, and what MatIdentity says comes back at the next sign-in.</summary>
    public bool CanRevoke(PlatformAdministrator admin) => !admin.IsDecided && !(admin.IsActive && Rows.Count(r => r.IsActive) == 1);

    public async Task<IActionResult> OnPostRevokeAsync(long personId, bool leaveCompanies)
    {
        string? error = await admins.RevokeAsync(personId, leaveCompanies);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage();
        }

        this.Notify(l["The right was removed."].Value);
        return personId == currentUser.UserId ? Redirect("/") : RedirectToPage();   // whoever gave it up themselves has no platform any more
    }
}
