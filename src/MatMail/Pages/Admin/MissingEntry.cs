using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin;

internal static class MissingEntry
{
    /// <summary>What a page was asked for is not there: deleted meanwhile, or of another tenant. The list says so.</summary>
    public static IActionResult Gone(this PageModel page, IStringLocalizer l, string list = "Index")
    {
        page.Notify(l["This entry no longer exists."].Value, NoticeKind.Warn);
        return page.RedirectToPage(list);
    }
}
