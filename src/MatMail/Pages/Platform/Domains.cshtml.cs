using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform;

public class DomainsModel(PlatformListService lists, DomainService domains, IStringLocalizer<SharedResource> l) : PlatformListModel(lists)
{
    public PageResult<PlatformDomainRow> Paged { get; private set; } = new(Array.Empty<PlatformDomainRow>(), 0, 1, 1, Pager.DefaultPageSize);

    public async Task OnGetAsync()
    {
        await LoadTenantsAsync();
        Paged = await Lists.DomainsAsync(Query);
        PageNumber = Paged.PageNumber;
    }

    /// <summary>The platform says that a domain belongs to its tenant. Back to the same list: the next one may wait there.</summary>
    public async Task<IActionResult> OnPostConfirmAsync(long id)
    {
        string? error = await domains.ConfirmAsync(id);
        this.Notify(error is null, l[error ?? "The domain is confirmed."].Value);
        return RedirectToPage(new { Search, TenantId, Status, Sort });
    }
}
