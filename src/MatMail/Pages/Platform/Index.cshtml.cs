using MatMail.Configuration;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Platform;

/// <summary>The start page of the platform: every tenant with what is in it (<see cref="PlatformListService.TenantsAsync"/>), and the server.</summary>
public class IndexModel(PlatformListService lists, AppConfig config, CertificateProvider certificates, NewPeopleService newPeople) : PageModel
{
    public IReadOnlyList<PlatformTenantRow> Rows { get; private set; } = Array.Empty<PlatformTenantRow>();

    public PlatformBackupState Backup { get; private set; } = new(null, 0, false);

    /// <summary>Domains that nobody has said yes to yet.</summary>
    public int DomainsToConfirm { get; private set; }

    public string Hostname => config.Server.Hostname;

    public CertificateInfo? Certificate => certificates.Describe();

    public IdentityState Identity { get; private set; }

    /// <summary>MatIdentity is connected and nobody has said yet which company new people belong to.</summary>
    public bool TurnsNewPeopleAway { get; private set; }

    public async Task OnGetAsync()
    {
        Task<IdentityState> identity = newPeople.StateAsync(HttpContext.RequestAborted);   // MatIdentity may take its time: it is asked meanwhile
        Rows = await lists.TenantsAsync(HttpContext.RequestAborted);
        Backup = await lists.BackupStateAsync(HttpContext.RequestAborted);
        DomainsToConfirm = await lists.DomainsToConfirmAsync(HttpContext.RequestAborted);
        Identity = await identity;
        TurnsNewPeopleAway = Identity is IdentityState.Connected or IdentityState.Silent && await newPeople.GetAsync(HttpContext.RequestAborted) is { NeedsChoice: true };
    }
}
