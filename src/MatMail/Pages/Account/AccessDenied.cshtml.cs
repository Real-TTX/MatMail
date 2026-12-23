using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Account;

public class AccessDeniedModel(CurrentUser current) : PageModel
{
    /// <summary>The tenant that is open, for somebody who works in several: the page may be one of another.</summary>
    public string? OpenCompany => current.Companies.Count > 1 ? current.TenantName : null;

    /// <summary>Without a session there is nothing to say about a company or a right: first they sign in.</summary>
    public IActionResult OnGet() => current.IsAuthenticated ? Page() : Redirect(SignInPage.Path);
}
