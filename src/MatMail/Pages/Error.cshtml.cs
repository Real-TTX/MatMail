using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages;

/// <summary>
/// What a refused request shows. It is run again for that with its own method: without the exemption a POST of somebody whose session has ended would be
/// checked for its token here and answer 400 instead of 401, and the mail client would not know that it only has to sign in.
/// </summary>
[IgnoreAntiforgeryToken]
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
public class ErrorModel : PageModel
{
    [BindProperty(SupportsGet = true, Name = "code")]
    public int Code { get; set; }

    public void OnGet()
    {
        if (Code == 0)
        {
            Code = Response.StatusCode >= 400 ? Response.StatusCode : 500;
        }
    }
}
