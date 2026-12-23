namespace MatMail.Services;

/// <summary>
/// Addresses that stay open for a user who is held back until something is done: a forced password change, the set-up of a required
/// second factor. A fixed list, not "anything with a file extension": the mail API has addresses that end in a file name (attachments,
/// inline pictures), and those must stay closed.
/// </summary>
public static class GatePaths
{
    private static readonly string[] StaticPrefixes = { "/matui/", "/css/", "/js/", "/icons/", "/brand/", "/favicon" };

    /// <summary>The toolkit, style sheets, scripts, icons, logos and accent of a tenant and the favicon that every page needs to be drawn.</summary>
    public static bool IsStatic(string path) => StaticPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>One of these pages, by segments like the routing: a slash at the end is the same page.</summary>
    public static bool IsOneOf(PathString path, params string[] pages) => pages.Any(page => path.StartsWithSegments(page));

    /// <summary>
    /// Whether it is really them, somebody without a password here shows by a fresh sign-in through MatIdentity (<see cref="TwoFactorService.SignInAgainMessage"/>).
    /// The page behind a gate asks for it, so the way there is open; the sign-in page as such is not. Whoever has a second factor comes back to the page for its
    /// code, with the ticket of the first step; without the ticket there is nothing to do there.
    /// </summary>
    public static bool IsSignInAgain(HttpRequest request)
        => (HttpMethods.IsGet(request.Method) && request.Path.StartsWithSegments("/Account/Login") && request.Query["again"] == "1")
            || (request.Path.StartsWithSegments("/Account/TwoFactor") && request.Cookies.ContainsKey(TwoFactorTicket.CookieName));
}
