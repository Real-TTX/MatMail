using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// The own profile. It says first who one is here – the address, the way in, the company –, then come the details that stand in a signature.
/// </summary>
public class IndexModel(AccountService account, CurrentUser current, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    public AccountView Me { get; private set; } = default!;

    /// <summary>The link that confirms the address of the account is on its way.</summary>
    public bool LinkIsOut => Me.PendingEmail is not null && Me.PendingEmail == Me.Email;

    /// <summary>The contact address is from the time before people signed in with their e-mail. Whoever has one may change it or take it away.</summary>
    public bool ShowContactAddress => !string.IsNullOrEmpty(Me.ContactEmail);

    /// <summary>Where they are a guest: with another company open, the shell shows its name and the profile the one the account belongs to.</summary>
    public string OtherCompanies => string.Join(", ", current.Companies.Where(c => !c.IsHome).Select(c => c.Name));

    public string WayIn => Me switch
    {
        { DirectoryName: { } directory } => string.Format(l["Through the directory {0}"].Value, directory),
        { IdentityEnabled: true, Connected: true, HasPassword: true } => l["Through MatIdentity or with your password"].Value,
        { IdentityEnabled: true, Connected: true } => l["Through MatIdentity"].Value,
        _ => l["With your password"].Value,
    };

    public class InputModel : IPersonFields
    {
        public string DisplayName { get; set; } = string.Empty;
        public string? ContactEmail { get; set; }
        public string? JobTitle { get; set; }
        public string? Phone { get; set; }
        public string? Salutation { get; set; }
        public string? Title { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Department { get; set; }
        public string? Mobile { get; set; }
        public string? Fax { get; set; }
    }

    public async Task OnGetAsync()
    {
        Me = await account.GetAsync();
        AccountDetails details = Me.Details;
        Input = new InputModel
        {
            DisplayName = Me.DisplayName,
            ContactEmail = Me.ContactEmail,
            JobTitle = details.JobTitle,
            Phone = details.Phone,
            Salutation = details.Salutation,
            Title = details.Title,
            FirstName = details.FirstName,
            LastName = details.LastName,
            Department = details.Department,
            Mobile = details.Mobile,
            Fax = details.Fax,
        };
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var details = new AccountDetails(
            Input.Salutation, Input.Title, Input.FirstName, Input.LastName, Input.JobTitle, Input.Department, Input.Phone, Input.Mobile, Input.Fax);

        // A form without the field (the address came while it was open, or the page is from before an update) must not take the address away.
        string? contact = Request.Form.ContainsKey("Input.ContactEmail") ? Input.ContactEmail : (await account.GetAsync()).ContactEmail;
        string? error = await account.SaveProfileAsync(Input.DisplayName, contact, details);
        if (error is not null)
        {
            ModelState.AddModelError(UserService.FieldOf(error) is { } field ? $"Input.{field}" : string.Empty, l[error]);
            Me = await account.GetAsync();
            return Page();
        }

        this.Notify(l["Your profile was saved."].Value);
        return RedirectToPage();
    }

    /// <summary>The link that confirms the address of the account. It goes to that address, so nothing else has to be shown.</summary>
    public async Task<IActionResult> OnPostSendLinkAsync()
    {
        Me = await account.GetAsync();
        if (Me.Email is not null && await account.RequestEmailAsync(Me.Email, new Reauthentication(null, null, null, null)) is { Error: { } error })
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
        }

        return RedirectToPage();
    }
}
