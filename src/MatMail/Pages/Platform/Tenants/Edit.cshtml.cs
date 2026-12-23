using System.Security.Claims;
using MatMail.Data;
using MatMail.Pages.Admin;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Tenants;

/// <summary>One tenant: its name, whether it is on, who administers it, and the way into it. Without an id a new one is made.</summary>
public class EditModel(
    TenantService tenants, MembershipService members, SignInService signIn, KeptPassword kept, MatPlatformSettings platform, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>Who administers a new tenant.</summary>
    public const string Myself = "me";
    public const string SomebodyElse = "other";

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The password that was typed before the form came back (<see cref="KeptPassword"/>).</summary>
    [BindProperty]
    public string? HeldPassword { get; set; }

    public bool IsEdit => Id != 0;

    /// <summary>The tenant as it is saved; null for a new one.</summary>
    public TenantDetails? Company { get; private set; }

    /// <summary>With MatIdentity a new person needs no password here.</summary>
    public bool PasswordIsOptional => platform.IdentityEnabled;

    public class InputModel
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool IsActive { get; set; } = true;

        /// <summary><see cref="Myself"/> or <see cref="SomebodyElse"/>; null: the page that was sent did not ask.</summary>
        public string? Administrator { get; set; }
        public string? AdminEmail { get; set; }
        public string? AdminName { get; set; }
        public string? AdminPassword { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!IsEdit)
        {
            Input.Administrator = Myself;
            return Page();
        }

        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        Input = new InputModel { Name = Company!.Name, Description = Company.Description, IsActive = Company.IsActive };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!IsEdit)
        {
            return await CreateAsync();
        }

        string? error = await tenants.UpdateAsync(Id, Input.Name, Input.Description, Input.IsActive);
        if (error is null)
        {
            this.Notify(l["The company was saved."].Value);
            return RedirectToPage("Index");
        }

        if (error == TenantService.NoTenant || !await LoadAsync())
        {
            return this.Gone(l);
        }

        ModelState.AddModelError(error == TenantService.OwnStaysOn ? "Input.IsActive" : "Input.Name", l[error]);
        return Page();
    }

    private async Task<IActionResult> CreateAsync()
    {
        if (Input.Administrator is not (Myself or SomebodyElse))
        {
            // A page from before an update has other fields: a company without the administrator who was typed there would look like a success.
            ModelState.AddModelError(string.Empty, l["Choose one of the options."]);
            return Page();
        }

        (Input.AdminPassword, HeldPassword) = this.TakeBack(kept, l, "Input.AdminPassword", Input.AdminPassword, HeldPassword);
        if (!ModelState.IsValid)
        {
            return Page();
        }

        bool myself = Input.Administrator == Myself;
        FirstAdministrator first = myself ? new FirstAdministrator(true) : new FirstAdministrator(false, Input.AdminEmail, Input.AdminName, Input.AdminPassword);
        (Tenant? created, string? error) = await tenants.CreateAsync(Input.Name, Input.Description, first);
        if (created is null)
        {
            string field = FieldOf(error, myself);
            ModelState.AddModelError(field, l[error!]);
            HeldPassword = field == "Input.AdminPassword" ? null : HeldPassword;   // a password that will not do is not kept
            return Page();
        }

        this.Notify(string.Format(l["{0} was created."].Value, created.Name));
        return myself && await OpenAsync(created.Id) ? LocalRedirect("/Admin") : RedirectToPage(new { created.Id });
    }

    /// <summary>The own company is filled in next, so it is opened right away.</summary>
    private async Task<bool> OpenAsync(long tenantId)
        => Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid token) && await signIn.SwitchTenantAsync(token, tenantId);

    /// <summary>The field of the page an error belongs to. What is wrong with a name is said of the tenant and of the person in the same words.</summary>
    private string FieldOf(string? error, bool myself) => error switch
    {
        TenantService.NameTaken => "Input.Name",
        UserService.NameMissing => myself || string.IsNullOrWhiteSpace(Input.Name) ? "Input.Name" : "Input.AdminName",
        TenantService.NameTooLong => Input.Name?.Trim().Length > TenantService.NameLength ? "Input.Name" : "Input.AdminName",
        _ => UserService.FieldOf(error) switch
        {
            nameof(UserInput.Email) => "Input.AdminEmail",
            nameof(UserInput.Password) => "Input.AdminPassword",
            _ => string.Empty,
        },
    };

    /// <summary>A platform administrator becomes an administrator of the tenant: from then on it is one of their own companies.</summary>
    public async Task<IActionResult> OnPostAddMeAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string? error = await members.AddSelfAsync(Id);
        this.Notify(error is null, error is null ? string.Format(l["You belong to {0} now."].Value, Company!.Name) : l[error].Value);
        return RedirectToPage(new { Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string? error = await tenants.DeleteAsync(Id);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(string.Format(l["{0} was deleted."].Value, Company!.Name));
        return RedirectToPage("Index");
    }

    private async Task<bool> LoadAsync()
    {
        Company = await tenants.FindAsync(Id, HttpContext.RequestAborted);
        return Company is not null;
    }
}
