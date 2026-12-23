using System.Globalization;
using MatMail.Controls;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>
/// The company belongs to the session, so a change in one tab changes all of them. A form of the administration or of the mail rules that was opened
/// before would then act on the other company, some of them without naming anything ("Clear finished"). So every one of these forms says for which
/// company it is (<see cref="CompanyField"/>), and one that names another company, or none, is turned away.
/// It stands before the authorization: whoever may administer one of their companies and not the other has to read what happened, too, and not "No access".
/// Up to here nothing of the page has run.
/// </summary>
public sealed class CompanyFormMiddleware(RequestDelegate next)
{
    public const string NothingChanged = "You are working in {0} now. Nothing was changed.";

    private const string Administration = "/Admin";
    private static readonly string[] Areas = [Administration, "/Account/Rules"];

    /// <summary>Where the pages act on the open company; everything else is about the person or the installation.</summary>
    public static bool IsAboutCompany(PathString path) => Array.Exists(Areas, a => path.StartsWithSegments(a));

    public async Task InvokeAsync(HttpContext http, CurrentUser current, IStringLocalizer<SharedResource> l)
    {
        string? area = !current.IsAuthenticated || IsRead(http.Request.Method) ? null : Array.Find(Areas, a => http.Request.Path.StartsWithSegments(a));
        if (area is null)
        {
            await next(http);
            return;
        }

        bool? isHere = await IsForAsync(http, current.TenantId);
        if (isHere is null)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        else if (isHere is true)
        {
            await next(http);
        }
        else
        {
            http.Notify(string.Format(l[NothingChanged].Value, current.TenantName), NoticeKind.Warn);
            http.Response.Redirect(area == Administration && !current.CanAdminister ? "/Account" : area);   // the dashboard would only say "No access"
        }
    }

    /// <summary>Whether the form was made for this company; null: it cannot be read.</summary>
    private static async Task<bool?> IsForAsync(HttpContext http, long? company)
    {
        if (!http.Request.HasFormContentType)
        {
            return false;
        }

        try
        {
            IFormCollection form = await http.Request.ReadFormAsync(http.RequestAborted);
            return form[CompanyField.Name].ToString() == company?.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static bool IsRead(string method) => HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
}
