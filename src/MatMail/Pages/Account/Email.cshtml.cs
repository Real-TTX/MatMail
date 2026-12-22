using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// The address somebody signs in with: they enter another one here and show that it is them. The address of their own mailbox counts at once, any other
/// one when the link is opened that goes to it; until then this page says so.
/// </summary>
public class EmailModel(AccountService account, TwoFactorService twoFactor, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public IdentityInput Proof { get; set; } = new();

    public class InputModel
    {
        public string Email { get; set; } = string.Empty;
    }

    public AccountView Me { get; private set; } = default!;

    /// <summary>Another address whose link has not been opened yet. (A link for the address one has is a matter of the profile.)</summary>
    public string? Waiting => Me.PendingEmail == Me.Email ? null : Me.PendingEmail;

    /// <summary>Mail programs that sign in with the address of now stop working. That of the own mailbox goes on.</summary>
    public bool OldAddressIsUsed => Me.Email is not null && !Me.EmailIsOwnMailbox;

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        Input.Email = Waiting ?? await account.SuggestEmailAsync() ?? Me.Email ?? string.Empty;
        return Me.DirectoryName is null ? Page() : NotHere();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        if (Me.DirectoryName is not null)
        {
            return NotHere();
        }

        EmailRequest request = await account.RequestEmailAsync(Input.Email, Proof.Answer(HttpContext));
        switch (request.Status)
        {
            case EmailRequestStatus.LinkSent:
                return AccountNames.Normalize(Input.Email) == Me.Email ? Redirect("/Account") : RedirectToPage();
            case EmailRequestStatus.Refused:
                if (!Proof.TakeError(ModelState, nameof(Proof), request.Error!, l[request.Error!]))
                {
                    ModelState.AddModelError("Input.Email", l[request.Error!]);
                }

                return Page();
            default:
                this.Notify(string.Format(l["You sign in with {0} now."].Value, AccountNames.Normalize(Input.Email)));
                return Redirect("/Account");
        }
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        await account.CancelEmailAsync();
        return Redirect("/Account");
    }

    /// <summary>The directory says which address its people have.</summary>
    private RedirectResult NotHere()
    {
        this.Notify(l[AccountService.EmailFromDirectory].Value, NoticeKind.Info);
        return Redirect("/Account");
    }

    private async Task LoadAsync()
    {
        Me = await account.GetAsync();
        Proof.Question = await twoFactor.AskIdentityAsync(Me.Id, User.SessionToken());
    }
}
