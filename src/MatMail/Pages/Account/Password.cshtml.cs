using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

public class PasswordModel(AccountService account, AppPasswordService appPasswords, CurrentUser current, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>Why the password cannot be changed here: it is the one of a directory, or there is none. Null: it can.</summary>
    public string? NotHere { get; private set; }

    /// <summary>A new password does not touch them: whoever changes it because somebody else knows it has to look there, too.</summary>
    public bool HasAppPasswords { get; private set; }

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
        if (NotHere is not null)
        {
            return Page();
        }

        string? strength = SignInService.ValidatePasswordStrength(Input.New);
        if (strength is not null)
        {
            ModelState.AddModelError("Input.New", l[strength]);
        }
        else if (Input.New == Input.Current)
        {
            ModelState.AddModelError("Input.New", l["Choose a password that is not the current one."]);   // else a forced change would change nothing
        }
        else if (Input.New != Input.Repeat)
        {
            ModelState.AddModelError("Input.Repeat", l["The passwords do not match."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        string? error = await account.ChangePasswordAsync(Input.Current, Input.New, User.SessionToken(), HttpContext.ClientAddress());
        if (error is not null)
        {
            ModelState.AddModelError("Input.Current", l[error == SignInService.WrongPasswordMessage ? "The current password is wrong." : error]);
            return Page();
        }

        // Whoever was held back here until now goes on to where they wanted to go: to their mail.
        string? still = await appPasswords.StillWorkingAsync(current.UserId ?? 0, l, HttpContext.RequestAborted);
        this.Notify(l["Your password was changed."].Value + (still is null ? null : " " + still));
        return Redirect(User.HasClaim(AppClaims.MustChangePassword, "1") ? "/" : "/Account/Password");
    }

    private async Task LoadAsync()
    {
        AccountView me = await account.GetAsync();
        NotHere = me.DirectoryName is { } directory ? string.Format(l["Change your password in the directory {0}."].Value, directory)
            : me.HasPassword ? null
            : l[AccountService.NoPasswordHere].Value;
        HasAppPasswords = NotHere is null && await appPasswords.CountAsync(current.UserId ?? 0, HttpContext.RequestAborted) > 0;
    }
}
