using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Administrators;

/// <summary>
/// Makes somebody who has an account (in any tenant) a platform administrator, in two steps on one page: the address finds the person, then the page
/// says who it is and who manages the account. The second step sends the person and not the address again: it could be somebody else's by then.
/// </summary>
public class AddModel(PlatformAdminService admins, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public string? Email { get; set; }

    /// <summary>Who was found; null: the first step.</summary>
    public PlatformCandidate? Person { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync()
    {
        (Person, string? error) = await admins.FindAsync(Email);
        if (error is not null)
        {
            ModelState.AddModelError(nameof(Email), l[error]);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostGiveAsync(long personId)
    {
        string? error = await admins.GrantAsync(personId);
        if (error is not null)
        {
            ModelState.AddModelError(nameof(Email), l[error]);
            return Page();
        }

        this.Notify(l["The right was given."].Value);
        return RedirectToPage("Index");
    }
}
