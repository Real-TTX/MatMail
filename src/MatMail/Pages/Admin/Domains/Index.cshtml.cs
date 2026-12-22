using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Admin.Domains;

public class IndexModel(DomainService domains) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    public PageResult<DomainRow> Paged { get; private set; } = new(Array.Empty<DomainRow>(), 0, 1, 1, Pager.DefaultPageSize);

    /// <summary>The list is empty because of what was asked for, and not because there is nothing.</summary>
    public bool IsFiltered => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrEmpty(Status);

    public async Task OnGetAsync()
    {
        Paged = await domains.ListAsync(Search, Status, Sort, PageNumber);
        PageNumber = Paged.PageNumber;
    }
}
