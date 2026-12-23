using System.Globalization;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Connections;

/// <summary>The connection with MatIdentity: whether there is one and it works, how to make one, who is connected and where new people go.</summary>
public class IndexModel(NewPeopleService newPeople, WebAddress address, MatPlatformSettings platform, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The choice "nobody without an invitation". The empty value is no choice at all.</summary>
    private const string Nobody = "nobody";

    /// <summary>The id of a tenant, <see cref="Nobody"/> or empty.</summary>
    [BindProperty]
    public string? Company { get; set; }

    [BindProperty]
    public List<long> Domains { get; set; } = [];

    /// <summary>Asked whenever the page is drawn.</summary>
    public IdentityState State { get; private set; }

    /// <summary>MatMail has all it needs for MatIdentity, whether that one answers or not.</summary>
    public bool IsSetUp => State is IdentityState.Connected or IdentityState.Silent;

    /// <summary>The name of the server of MatIdentity, as people know it from the address line.</summary>
    public string IdentityName => Uri.TryCreate(platform.Authority, UriKind.Absolute, out Uri? uri) ? uri.Authority : platform.Authority ?? string.Empty;

    /// <summary>What has to be set where MatMail runs, ready to be copied.</summary>
    public string Variables => string.Join('\n',
        $"{MatPlatformSettings.AuthorityVariable}={platform.Authority ?? "https://id.example.com"}",
        $"{MatPlatformSettings.ClientIdVariable}={platform.ClientId}",
        $"{MatPlatformSettings.ClientSecretVariable}=");

    /// <summary>Where MatIdentity sends people back to.</summary>
    public string ReturnAddress { get; private set; } = string.Empty;

    public NewPeopleView View { get; private set; } = new([], null, false, [], 0, 0);

    /// <summary>There are several tenants and nobody has decided, or the chosen one is gone: new people are turned away now.</summary>
    public bool NeedsChoice => View.CompanyId is null && !View.Nobody;

    public IReadOnlyList<SelectListItem> CompanyItems { get; private set; } = [];

    public IReadOnlyList<SelectListItem> DomainItems { get; private set; } = [];

    public async Task OnGetAsync()
    {
        await LoadAsync();
        Company = View.Nobody ? Nobody : IdOf(View.CompanyId);
        Domains = View.Domains.Where(d => d.Released).Select(d => d.Id).ToList();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        bool nobody = Company == Nobody;
        long? tenantId = long.TryParse(Company, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;
        string? error = nobody || tenantId is not null ? await newPeople.SaveAsync(tenantId, nobody, Domains) : "Choose a company.";
        if (error is not null)
        {
            // The chosen one was deleted or switched off while the page was open: it is no longer in the list, so another one has to be chosen.
            ModelState.AddModelError(nameof(Company), l[error == MembershipService.CannotBeOpened ? "Choose a company." : error]);
            await LoadAsync();
            return Page();
        }

        this.Notify(l["The settings were saved."].Value);
        return RedirectToPage();
    }

    private static string IdOf(long? id) => id?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    private async Task LoadAsync()
    {
        State = await newPeople.StateAsync(HttpContext.RequestAborted);
        View = await newPeople.GetAsync(HttpContext.RequestAborted) ?? View;
        ReturnAddress = await address.ForLinksAsync(HttpContext.RequestAborted) + MatIdentitySignIn.CallbackPath;

        var companies = View.Companies.Select(c => new SelectListItem(c.Name, IdOf(c.Id))).Append(new SelectListItem(l["None, only by invitation"].Value, Nobody));
        CompanyItems = (NeedsChoice ? companies.Prepend(new SelectListItem(l["Choose a company…"].Value, string.Empty)) : companies).ToList();
        DomainItems = View.Domains.Select(d => new SelectListItem($"{d.Name} – {d.CompanyName}{(d.Confirmed ? string.Empty : $" ({l["Not confirmed"].Value})")}", IdOf(d.Id))).ToList();   // to take it in confirms it: nobody does that unseen
    }
}
