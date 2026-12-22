using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

public class IndexModel(AccountService account, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    public string AccountName { get; private set; } = string.Empty;
    public string TenantName { get; private set; } = string.Empty;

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
        AccountView view = await LoadAsync();
        AccountDetails details = view.Details;
        Input = new InputModel
        {
            DisplayName = view.DisplayName,
            ContactEmail = view.ContactEmail,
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
        string? error = await account.SaveProfileAsync(Input.DisplayName, Input.ContactEmail, details);
        if (error is not null)
        {
            ModelState.AddModelError($"Input.{UserService.FieldOf(error)}", l[error]);
            await LoadAsync();
            return Page();
        }

        this.Notify(l["Your profile was saved."].Value);
        return RedirectToPage();
    }

    private async Task<AccountView> LoadAsync()
    {
        AccountView view = await account.GetAsync();
        AccountName = view.Email ?? view.Username ?? string.Empty;
        TenantName = view.HomeCompany;
        return view;
    }
}
