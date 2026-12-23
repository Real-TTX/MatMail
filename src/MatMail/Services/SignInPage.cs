using Microsoft.AspNetCore.Mvc;

namespace MatMail.Services;

/// <summary>
/// The addresses of the sign-in page and its sentences. Whatever happens on the way in – a wrong turn at MatIdentity, another account, the code – two things stay
/// in the address: the tenant whose page it is, and the page the person wanted to open.
/// </summary>
public static class SignInPage
{
    public const string Path = "/Account/Login";

    /// <summary>The form for the password, also when MatIdentity signs people in.</summary>
    public const string Local = "local=1";

    /// <summary>Sign in at MatIdentity, which has to ask who it is; also for somebody who is signed in.</summary>
    public const string Again = "again=1";

    /// <summary>The page stays where it is instead of going on to MatIdentity.</summary>
    public const string SignedOut = "signedOut=1";

    public const string SsoError = "ssoError=1";

    /// <summary>What a failed sign-in at MatIdentity says, whatever the reason was: the person cannot do anything about it.</summary>
    public const string DidNotWork = "The sign-in through MatIdentity did not work.";

    /// <summary>MatIdentity sent somebody whose account here is another one than the one this is about: nothing was connected.</summary>
    public const string BelongsToAnother = "This MatIdentity account belongs to another account here.";

    /// <summary>Somebody chose another account at MatIdentity that does not come in at once, and the session that is open goes on ({0}: its account).</summary>
    public const string StillSignedIn = "You are still signed in as {0}. Sign out first to use another account.";

    /// <param name="state">What the page is to do, one of the words above or several with an ampersand.</param>
    /// <param name="company">The short name of the tenant (/t/name).</param>
    public static string Address(string? state = null, string? company = null, string? returnUrl = null)
    {
        string[] parts =
        [
            state ?? string.Empty,
            string.IsNullOrWhiteSpace(company) ? string.Empty : "t=" + Uri.EscapeDataString(company),
            string.IsNullOrWhiteSpace(returnUrl) || returnUrl == "/" ? string.Empty : "returnUrl=" + Uri.EscapeDataString(returnUrl),
        ];
        string query = string.Join('&', parts.Where(p => p.Length > 0));
        return query.Length == 0 ? Path : Path + "?" + query;
    }

    private static readonly Uri Site = new("http://localhost");

    /// <summary>
    /// The page the person wanted, or the start: only a page of this site, the way the server will see the address. Without dots, and what is left of it is
    /// looked at again (<c>/.//elsewhere</c> would be another site); escaped, because the browser is sent on by a header, which takes ASCII only. No server
    /// takes a path with a null character, and reading it as one throws.
    /// </summary>
    public static string WayBack(this IUrlHelper url, string? returnUrl)
        => url.IsLocalUrl(returnUrl) && Uri.TryCreate(Site, returnUrl, out Uri? page) && url.IsLocalUrl(page.PathAndQuery) && !page.AbsolutePath.Contains("%00")
            ? page.PathAndQuery + page.Fragment : "/";

    /// <summary>The path of such an address, without its query and its fragment.</summary>
    public static PathString PathOf(string wayBack) => PathString.FromUriComponent(new Uri(Site, wayBack));

    /// <summary>Why somebody whom MatIdentity knows does not come in, and what to do about it: the key of the sentence.</summary>
    public static string SentenceOf(ExternalRefusal refusal) => refusal switch
    {
        ExternalRefusal.NoAddress => "MatIdentity has no e-mail address of yours. Enter one there.",
        ExternalRefusal.Unconfirmed => "Your e-mail address is not confirmed at MatIdentity yet. Confirm it there.",
        ExternalRefusal.NoCompany => "You do not belong to a company here yet. Ask an administrator for an invitation.",
        ExternalRefusal.ElsewhereFirst => "Your e-mail address belongs to another company here. Ask its administrator to add you.",
        ExternalRefusal.Disabled => SignInService.NotActiveMessage,
        ExternalRefusal.Several => "Several accounts belong to your address. An administrator has to sort this out.",
        ExternalRefusal.Taken => "Your account is connected with another person of MatIdentity. An administrator can disconnect it.",
        ExternalRefusal.Exists => "There is an account with your e-mail address here. Sign in with the password and connect it in your profile.",
        ExternalRefusal.NoPassword => AccountService.NoPasswordHere,
        _ => DidNotWork,
    };
}
