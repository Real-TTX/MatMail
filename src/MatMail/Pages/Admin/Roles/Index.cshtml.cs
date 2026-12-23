using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Roles;

public class IndexModel(MatMailDbContext db, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    public PageResult<RoleRow> Paged { get; private set; } = new(Array.Empty<RoleRow>(), 0, 1, 1, Pager.DefaultPageSize);

    /// <param name="Name">As the page shows it, like <paramref name="About"/>.</param>
    public sealed record RoleRow(long Id, string Name, string? About, int PermissionCount, int Users);

    public async Task OnGetAsync()
    {
        // All of them, there are few: the built-in ones are stored in English, and one searches and sorts what one reads.
        var stored = await db.Roles.AsNoTracking()
            .Select(r => new { r.Id, r.Name, r.IsBuiltIn, r.Description, Permissions = r.Permissions.Length, Users = db.UserRoles.Count(ur => ur.RoleId == r.Id) }).ToListAsync();
        IEnumerable<RoleRow> rows = stored.Select(r =>
        {
            var label = new RoleLabel(r.Name, r.IsBuiltIn);
            return new RoleRow(r.Id, RoleText.Name(label, l), RoleText.Description(label, r.Description, l), r.Permissions, r.Users);
        });
        if (Search?.Trim() is { Length: > 0 } wanted)
        {
            rows = rows.Where(r => $"{r.Name}\n{r.About}".Contains(wanted, StringComparison.CurrentCultureIgnoreCase));
        }

        rows = Sort switch
        {
            "name_desc" => rows.OrderByDescending(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            "users_desc" => rows.OrderByDescending(r => r.Users).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        Paged = Pager.PageOf(rows.ToList(), PageNumber);
        PageNumber = Paged.PageNumber;
    }
}
