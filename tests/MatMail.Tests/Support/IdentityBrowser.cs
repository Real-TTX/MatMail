using System.Net;
using System.Text.RegularExpressions;
using MatMail.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace MatMail.Tests.Support;

/// <summary>
/// A browser with its own cookies against a <see cref="PlatformFactory"/>; the callback of MatIdentity (<c>/signin-oidc</c>) is run in the app's
/// services with <see cref="MatIdentitySignIn.CompleteSignInAsync"/> and the cookies it sets are handed over, so no MatIdentity has to run. The
/// address it answers with is the one the browser is sent to, MatMail's own ones included (<see cref="MailIdentityUsers.TargetOf"/>).
/// </summary>
internal sealed partial class IdentityBrowser
{
    private static readonly Uri Base = new("http://localhost");
    private readonly PlatformFactory _site;
    private readonly CookieContainer _cookies = new();

    public IdentityBrowser(PlatformFactory site)
    {
        _site = site;
        Client = site.CreateDefaultClient(Base, new CookieContainerHandler(_cookies));
    }

    public HttpClient Client { get; }

    public bool HasPendingLink => _cookies.GetCookies(Base)[MatIdentityPendingLink.CookieName] is { Expired: false } cookie && cookie.Value.Length > 0;

    public void SetPendingLink(string value) => _cookies.Add(Base, new Cookie(MatIdentityPendingLink.CookieName, value, "/"));

    /// <summary>The person this browser keeps for a page, as the page reads it.</summary>
    public MatIdentityPendingLink? ReadPendingLink()
    {
        var http = new DefaultHttpContext { RequestServices = _site.Services };
        http.Request.Headers.Cookie = _cookies.GetCookieHeader(Base);
        return MatIdentityPendingLink.Peek(http);
    }

    /// <summary>What <c>/signin-oidc</c> does after MatIdentity signed the person in; the cookies it sets go into this browser.</summary>
    /// <param name="company">The short name of the company whose sign-in page the person came from.</param>
    public async Task<string> SignInThroughIdentityAsync(MatIdentityPerson person, string? company = null)
    {
        using IServiceScope scope = _site.Services.CreateScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost");
        http.Items[MailIdentityUsers.CompanyItem] = company;
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;
        try
        {
            string target = await MatIdentitySignIn.CompleteSignInAsync(http, person);
            target = MailIdentityUsers.TargetOf(http) ?? target;
            TakeCookies(http);
            return target;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>The cookies of an answer that was made without this browser.</summary>
    public void TakeCookies(HttpContext http)
    {
        foreach (SetCookieHeaderValue cookie in SetCookieHeaderValue.ParseList(http.Response.Headers.SetCookie.Select(c => c ?? string.Empty).ToList()))
        {
            _cookies.Add(Base, new Cookie(cookie.Name.Value!, cookie.Value.Value, "/"));
        }
    }

    public async Task<HttpResponseMessage> SignInLocallyAsync(string login, string password)
    {
        string page = await Client.GetStringAsync("/Account/Login?local=1");
        return await Client.PostAsync("/Account/Login?local=1", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page),
            ["Input.LoginName"] = login,
            ["Input.Password"] = password,
            ["Input.Remember"] = "false",
        }));
    }

    /// <summary>The anti-forgery token of a page.</summary>
    public static string Token(string html) => TokenRegex().Match(html).Groups[1].Value;

    [GeneratedRegex(@"name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)""")]
    private static partial Regex TokenRegex();
}
