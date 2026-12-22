using System.Security.Claims;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

public class PasswordModel(AccountService account, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The directory (Active Directory, LDAP) that signs this user in: then the password is changed there, not here.</summary>
    public string? DirectoryName { get; private set; }

    public class InputModel
    {
        public string Current { get; set; } = string.Empty;
        public string New { get; set; } = string.Empty;
        public string Repeat { get; set; } = string.Empty;
    }

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        if (DirectoryName is not null)
        {
            return Page();
        }

        string? strength = SignInService.ValidatePasswordStrength(Input.New);
        if (strength is not null)
        {
            ModelState.AddModelError("Input.New", l[strength]);
        }
        else if (Input.New != Input.Repeat)
        {
            ModelState.AddModelError("Input.Repeat", l["The passwords do not match."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        Guid? session = Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid token) ? token : null;
        string? error = await account.ChangePasswordAsync(Input.Current, Input.New, session, HttpContext.ClientAddress());
        if (error is not null)
        {
            ModelState.AddModelError("Input.Current", l[error == SignInService.WrongPasswordMessage ? "The current password is wrong." : error]);
            return Page();
        }

        this.Notify(l["Your password was changed."].Value);
        return Redirect("/Account/Password");
    }

    private async Task LoadAsync() => DirectoryName = (await account.GetAsync()).DirectoryName;
}
