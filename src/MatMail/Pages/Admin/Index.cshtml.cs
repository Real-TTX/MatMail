using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin;

/// <summary>The start page of the administration: what to do next, the numbers and the latest events (<see cref="DashboardService"/>).</summary>
[Authorize]
public class IndexModel(DashboardService dashboard, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    public DashboardView View { get; private set; } = new([], [], null);

    public async Task<IActionResult> OnGetAsync()
    {
        if (!currentUser.CanAdminister)
        {
            return RedirectToPage("/Account/AccessDenied");
        }

        View = await dashboard.GetAsync(HttpContext.RequestAborted);
        return Page();
    }

    public string SentenceOf(DashboardStep step) => string.Format(l[step.Text].Value, step.Value);

    public string CategoryOf(ActivityLog entry) => Logs.IndexModel.CategoryText(entry.Category.ToString(), l);
}
