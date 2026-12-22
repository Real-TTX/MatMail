using MatMail.Services;

namespace MatMail.Pages.Platform.Tenants;

/// <summary>The tenants of the installation: who administers each, and the way into it.</summary>
public class IndexModel(PlatformListService lists) : PlatformListModel(lists)
{
    public PageResult<PlatformCompanyRow> Paged { get; private set; } = new(Array.Empty<PlatformCompanyRow>(), 0, 1, 1, Pager.DefaultPageSize);

    public async Task OnGetAsync()
    {
        Paged = await Lists.CompaniesAsync(Query);
        PageNumber = Paged.PageNumber;
    }
}
