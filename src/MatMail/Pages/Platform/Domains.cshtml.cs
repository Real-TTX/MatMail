using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform;

public class DomainsModel(PlatformListService lists, DomainService domains, IStringLocalizer<SharedResource> l) : PlatformListModel(lists)
{
    public PageResult<PlatformDomainRow> Paged { get; private set; } = new(Array.Empty<PlatformDomainRow>(), 0, 1, 1, Pager.DefaultPageSize);

    /// <summary>For each domain that waits: the people of other companies who have an address of it. Whoever confirms the domain knows them then.</summary>
    public ILookup<long, UnconfirmedElsewhere> Elsewhere { get; private set; } = Array.Empty<UnconfirmedElsewhere>().ToLookup(u => u.DomainId);

    public string QuestionFor(PlatformDomainRow domain)
    {
        string question = string.Format(l["Does {0} belong to {1}?"].Value, domain.Name, TenantName(domain.TenantId));
        var people = new PeopleElsewhere(Elsewhere[domain.Id].ToList());
        return people.All.Count == 0 ? question : $"{question} {l[PeopleElsewhere.Sentence].Value} {people.Names}";
    }

    public async Task OnGetAsync()
    {
        await LoadTenantsAsync();
        Paged = await Lists.DomainsAsync(Query);
        PageNumber = Paged.PageNumber;
        Elsewhere = await domains.UnconfirmedElsewhereAsync(Paged.Rows.Where(d => d.Waits).Select(d => d.Id).ToArray(), HttpContext.RequestAborted);
    }

    /// <summary>The platform says that a domain belongs to its tenant. Back to the same list: the next one may wait there.</summary>
    public async Task<IActionResult> OnPostConfirmAsync(long id)
    {
        string? error = await domains.ConfirmAsync(id);
        this.Notify(error is null, l[error ?? "The domain is confirmed."].Value);
        return RedirectToPage(new { Search, TenantId, Status, Sort });
    }
}
