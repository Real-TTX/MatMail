using MatMail.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin;

internal static class KeptPasswordField
{
    /// <summary>
    /// The password of a field, typed now or before the form came back, and what a hidden field takes along for the next time. Without it "Test connection"
    /// throws a new password away, and "Save" keeps the old one and says that all is well. One that can no longer be read is asked for again.
    /// </summary>
    public static (string? Password, string? Held) TakeBack(this PageModel page, KeptPassword kept, IStringLocalizer l, string field, string? typed, string? held)
    {
        (string? password, string? error) = kept.Read(typed, held);
        if (error is not null)
        {
            page.ModelState.AddModelError(field, l[error]);
        }

        return (password, kept.Keep(password));
    }
}
