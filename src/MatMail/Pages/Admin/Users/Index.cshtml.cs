using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Admin.Users;

/// <summary>Everybody who works in the company: the people at home here and the guests.</summary>
public class IndexModel(PeopleService people, MembershipService memberships) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public long? RoleId { get; set; }

    /// <summary>guests | nomailbox | noemail | nofactor | directory | inactive; the dashboard links here with it.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Show { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    public IReadOnlyList<PersonRow> People { get; private set; } = [];
    public int Count { get; private set; }
    public int TotalPages => Math.Max(1, (Count + Pager.DefaultPageSize - 1) / Pager.DefaultPageSize);
    public IReadOnlyList<RoleChoice> Roles { get; private set; } = [];
    public int OpenInvitations { get; private set; }
    public bool HasDirectory { get; private set; }

    public async Task OnGetAsync()
    {
        (People, Count) = await people.ListAsync(new PeopleQuery(Search, RoleId, Show, Sort, PageNumber), HttpContext.RequestAborted);
        PageNumber = Math.Clamp(PageNumber, 1, TotalPages);
        Roles = await people.ListRolesAsync(HttpContext.RequestAborted);
        HasDirectory = await people.HasDirectoryAsync(HttpContext.RequestAborted);
        OpenInvitations = InvitationsModel.CountOpen(await memberships.ListInvitationsAsync());
    }
}
