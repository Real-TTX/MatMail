using System.Security.Claims;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Services;

/// <summary>
/// The pages of the platform are about all companies: a platform administrator who opens one leaves the company they were looking into, and the session
/// is at home again. Only the visit of a person does that. What a script asks for (the progress of a backup in another tab) and what a browser fetches
/// ahead of a click change nothing.
/// </summary>
public sealed class PlatformHomeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, CurrentUser current)
    {
        // When the way home fails the page opens as it is: sent to the same address again, the browser would go round in circles.
        if (current.IsInForeignCompany && IsVisit(http) && await GoHomeAsync(http, current))
        {
            http.Response.Redirect(http.Request.GetEncodedPathAndQuery());
            return;
        }

        await next(http);
    }

    private static bool IsVisit(HttpContext http)
        => HttpMethods.IsGet(http.Request.Method)
           && http.Request.Path.StartsWithSegments("/Platform")
           && http.GetEndpoint()?.Metadata.GetMetadata<PageActionDescriptor>() is not null
           && Says(http, "Accept", "text/html")
           && !Says(http, "Sec-Purpose", "prefetch")
           && !Says(http, "Purpose", "prefetch");

    private static bool Says(HttpContext http, string header, string value) => http.Request.Headers[header].ToString().Contains(value, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> GoHomeAsync(HttpContext http, CurrentUser current)
        => current.HomeTenantId is long home
           && Guid.TryParse(http.User.FindFirstValue(AppClaims.SessionToken), out Guid token)
           && await http.RequestServices.GetRequiredService<SignInService>().SwitchTenantAsync(token, home);
}
