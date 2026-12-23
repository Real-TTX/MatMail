using System.Globalization;
using System.Security.Claims;
using MatMail.Data;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace MatMail.Platform;

/// <summary>
/// MatMail's side of the sign-in through MatIdentity (MatPlatform <see cref="IMatIdentityUsers"/>): the person becomes a local user in
/// <see cref="ExternalSignInService"/> (by <c>sub</c>, else a new one; the claim <c>role</c> when it is there) and gets MatMail's own session, with
/// the ID token kept for the sign-out. When an account here has proven the person's address it is not entered: MatPlatform keeps a pending link and
/// sends the browser to the local form (<c>?local=1&amp;link=1</c>); the account is linked after its own sign-in (<see cref="LinkPendingAsync"/>).
/// <para>
/// MatPlatform knows three ends of a sign-in, MatMail has more (<see cref="TargetOf"/>, <see cref="Wrap"/>): the code of the second factor – no session
/// comes into being without it –, the choice between invitations, and a refusal that says why. The key of a pending link says what it is for: the
/// id of a user, <see cref="JoinKey"/>, or <see cref="ConnectKey"/>.
/// </para>
/// Mail programs are not affected: IMAP and SMTP keep using the user's password or app passwords.
/// </summary>
public sealed class MailIdentityUsers(
    ExternalSignInService external,
    SignInService signIn,
    TwoFactorPolicy twoFactor,
    TwoFactorTicket ticket,
    BrandingService branding,
    IdentitySessionService identitySessions) : IMatIdentityUsers, IMatIdentitySessions
{
    /// <summary>The key of a pending link of somebody new who has invitations to choose from (/Account/Join).</summary>
    public const string JoinKey = "join";

    public const string JoinPath = "/Account/Join";
    public const string ConnectPath = "/Account/Connect";

    /// <summary>In the properties of a challenge: the id of the signed-in user who connects their account. Nobody is signed in then.</summary>
    public const string ConnectItem = "matmail:connect";

    /// <summary>In the properties of a challenge and in <see cref="HttpContext.Items"/>: the short name of the tenant whose sign-in page it was.</summary>
    public const string CompanyItem = "matmail:company";

    /// <summary>
    /// In the properties of a challenge and in <see cref="HttpContext.Items"/>, when somebody signs in again: who they are and which tenant they have open
    /// (<see cref="OpenKey"/>). The same person finds it open afterwards; another account starts at home.
    /// </summary>
    public const string OpenItem = "matmail:open";

    /// <summary>The return address of the sign-in at MatIdentity (MatPlatform does not hand it to <see cref="IMatIdentityUsers"/>).</summary>
    public const string ReturnUrlItem = "matmail:matidentity-return-url";

    private const string TargetItem = "matmail:matidentity-target";

    public async Task<MatIdentitySignInResult> SignInAsync(MatIdentityPerson person, HttpContext http, CancellationToken ct)
    {
        ExternalSignInResult result = await external.SignInAsync(
            new ExternalPerson(person.Subject, person.Email, person.Name, person.PreferredUserName, person.Role, person.EmailVerified) { SessionId = person.SessionId },
            http.ClientAddress(),
            ct);
        if (result.LinkTo is { } match)
        {
            // An account here has the person's address: it is linked only after its own sign-in (LinkPendingAsync), never by the address.
            http.Items[TargetItem] = SignInPageOf(http, SignInPage.Local + "&link=1");
            return MatIdentitySignInResult.LinkRequired(AccountKey(match.Id));
        }

        if (result.Join)
        {
            // MatPlatform keeps the person for the page as it does for a link; nobody is made before they have chosen.
            http.Items[TargetItem] = JoinPath;
            return MatIdentitySignInResult.LinkRequired(JoinKey);
        }

        if (!result.Succeeded)
        {
            http.Items[TargetItem] = SignInPageOf(http, "refused=" + CodeOf(result.Refusal));
            return MatIdentitySignInResult.Refused(result.Error ?? "refused");
        }

        http.Items[TargetItem] = await EnterAsync(http, result.User!, person.IdToken, person.SessionId, ct);
        return MatIdentitySignInResult.Success();
    }

    /// <summary>
    /// MatIdentity has shown that it is this user: their session is made, or, when they have a second factor, only the ticket for the page that asks for its
    /// code. Returns where the browser has to go; null: to the page the person wanted.
    /// </summary>
    public async Task<string?> EnterAsync(HttpContext http, User user, string? idToken, string? sessionId, CancellationToken ct)
    {
        var slug = http.Items[CompanyItem] as string;
        Brand? company = await branding.FindBySlugAsync(slug, ct);
        long? start = company?.TenantId ?? OpenCompanyOf(http, user.Id);
        if ((await twoFactor.GetStatusAsync(user, ct)).Enabled)
        {
            // An empty token still marks the ticket as one that comes from MatIdentity (it has to be Lax to survive the redirect chain).
            string? returnUrl = http.Items[ReturnUrlItem] as string;
            ticket.Issue(http, new PendingSignIn(user.Id, true, returnUrl, slug, idToken ?? string.Empty, sessionId, DateTime.UtcNow, start));
            return "/Account/TwoFactor" + (company is null ? string.Empty : "?t=" + Uri.EscapeDataString(slug!));
        }

        long startedIn = await signIn.SignInAsync(user, true, idToken, sessionId, start);
        await signIn.CompleteSignInAsync(user.Id, DateTime.UtcNow);

        // The sign-in page says that the person does not belong to the company it was for, and sends them on.
        return company is not null && startedIn != company.TenantId ? SignInPageOf(http, null) : null;
    }

    /// <summary>
    /// After a local sign-in that is complete (the password, and the code when the user has a second factor), right before the session is made:
    /// links the user with the person of MatIdentity whose link is pending in this browser (<see cref="MatIdentityPendingLink"/>), when it was made
    /// for exactly this user; another user links nothing, and the pending link is gone either way. Returns the link, whose ID token and session
    /// (<c>sid</c>) the session keeps (null: nothing was linked; the session is a plain local one also when the session of MatIdentity it came
    /// from has ended meanwhile).
    /// </summary>
    public async Task<MatIdentityPendingLink?> LinkPendingAsync(HttpContext http, User user, CancellationToken ct)
    {
        MatIdentityPendingLink? link = MatIdentityPendingLink.TakeFor(http, AccountKey(user.Id));
        if (link is null)
        {
            return null;
        }

        // Before the link: from then on the subject is somebody here, and a logout is counted for the user.
        bool ended = identitySessions.HasEnded(link.SessionId, link.Subject);
        ExternalSignInResult linked = await external.LinkAsync(user.Id, PersonOf(link), http.ClientAddress(), ct);
        return linked.Succeeded && !ended && !identitySessions.HasEnded(link.SessionId, user.Id, null) ? link : null;
    }

    /// <summary>
    /// The back-channel logout of MatIdentity (MatPlatform 1.4.0, <c>POST /signout-backchannel</c>): the sessions of the person end here too
    /// (<see cref="IdentitySessionService.EndSessionsAsync"/>: with a <c>sid</c> those that started with it, with the subject alone all of the user).
    /// </summary>
    public Task EndSessionsAsync(string? subject, string? sessionId, CancellationToken ct) => identitySessions.EndSessionsAsync(subject, sessionId, ct);

    /// <summary>The person a pending link stands for. MatPlatform keeps only people with a confirmed address, and so does <see cref="Wrap"/>.</summary>
    public static ExternalPerson PersonOf(MatIdentityPendingLink link)
        => new(link.Subject, link.Email, link.Name, link.PreferredUserName, link.Role, EmailVerified: true) { SessionId = link.SessionId };

    /// <summary>The key of a user in a <see cref="MatIdentityPendingLink"/>: their account waits for its own sign-in.</summary>
    public static string AccountKey(long userId) => userId.ToString(CultureInfo.InvariantCulture);

    /// <summary>What <see cref="OpenItem"/> says about a signed-in user.</summary>
    public static string OpenKey(long userId, long tenantId) => AccountKey(userId) + ":" + tenantId.ToString(CultureInfo.InvariantCulture);

    private static long? OpenCompanyOf(HttpContext http, long userId)
        => (http.Items[OpenItem] as string)?.Split(':') is [var who, var where] && who == AccountKey(userId)
            && long.TryParse(where, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;

    /// <summary>The key of a pending link that a signed-in user has started on their own page.</summary>
    public static string ConnectKey(long userId) => "connect:" + AccountKey(userId);

    /// <summary>Whether a pending link is about an account that waits for its own sign-in, the only kind the sign-in page has to do with.</summary>
    public static bool IsForSignIn(MatIdentityPendingLink? link) => long.TryParse(link?.Account, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>
    /// Whether a person of MatIdentity waits for the sign-in of another account than this one. <see cref="LinkPendingAsync"/> then links nothing, and the page has
    /// to say so: it had promised to connect.
    /// </summary>
    public static bool WaitsForAnother(HttpContext http, long userId)
        => MatIdentityPendingLink.Peek(http) is { } link && IsForSignIn(link) && link.Account != AccountKey(userId);

    /// <summary>A refusal as it stands in an address.</summary>
    public static string CodeOf(ExternalRefusal refusal) => refusal.ToString().ToLowerInvariant();

    /// <summary>The refusal a code in an address means; anything that is no code: none.</summary>
    public static ExternalRefusal RefusalOf(string? code)
        => Enum.GetValues<ExternalRefusal>().FirstOrDefault(r => r != ExternalRefusal.None && string.Equals(CodeOf(r), code, StringComparison.Ordinal));

    // ---- where the browser goes ------------------------------------------------------------------------------------------------------------

    /// <summary>The sign-in page the person came from: for the same company, and still on the way to the page they wanted.</summary>
    private static string SignInPageOf(HttpContext http, string? state) => SignInPage.Address(state, http.Items[CompanyItem] as string, http.Items[ReturnUrlItem] as string);

    /// <summary>Where the browser goes after the sign-in at MatIdentity when MatPlatform has no word for it; null: where MatPlatform says.</summary>
    public static string? TargetOf(HttpContext http) => http.Items[TargetItem] as string;

    /// <summary>
    /// Wraps MatPlatform's handling of the answer of MatIdentity: hands over what the challenge carried (return address, tenant), changes where the
    /// browser goes, and keeps a signed-in user who connects their account from being signed in as somebody else.
    /// </summary>
    public static void Wrap(OpenIdConnectOptions options)
    {
        Func<TicketReceivedContext, Task> signInLocally = options.Events.OnTicketReceived;
        options.Events.OnTicketReceived = async context =>
        {
            HttpContext http = context.HttpContext;
            if (WhoConnects(context.Properties) is { } userId)
            {
                context.HandleResponse();
                context.Response.Redirect(KeepForConnecting(http, context.Principal ?? new ClaimsPrincipal(), userId));
                return;
            }

            http.Items[ReturnUrlItem] = context.ReturnUri;
            http.Items[CompanyItem] = CompanyOf(context.Properties);
            http.Items[OpenItem] = context.Properties?.Items.TryGetValue(OpenItem, out string? open) == true ? open : null;
            await signInLocally(context);
            if (TargetOf(http) is { } target)
            {
                context.Response.Redirect(target);
            }
        };

        // Turned back at MatIdentity, or it failed: the person ends where they started.
        Func<RemoteFailureContext, Task> fail = options.Events.OnRemoteFailure;
        options.Events.OnRemoteFailure = async context =>
        {
            await fail(context);
            context.Response.Redirect(WhoConnects(context.Properties) is null
                ? SignInPage.Address(SignInPage.Local + "&" + SignInPage.SsoError, CompanyOf(context.Properties), context.Properties?.RedirectUri)
                : ConnectPath + "?refused=" + CodeOf(ExternalRefusal.NotUsable));
        };
    }

    private static string? CompanyOf(AuthenticationProperties? challenge) => challenge?.Items.TryGetValue(CompanyItem, out string? slug) == true ? slug : null;

    /// <summary>The signed-in user whose own page has started this; null: somebody signs in.</summary>
    private static long? WhoConnects(AuthenticationProperties? challenge)
        => challenge?.Items.TryGetValue(ConnectItem, out string? user) == true && long.TryParse(user, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;

    /// <summary>
    /// The person comes from their own page and has just shown who they are at MatIdentity: kept for that page, where the user decides. Without the ID
    /// token, which MatPlatform has not handed over: the session that is running goes on and never came from there.
    /// </summary>
    internal static string KeepForConnecting(HttpContext http, ClaimsPrincipal principal, long userId)
    {
        MatIdentityPerson person = MatIdentitySignIn.PersonFrom(principal, null);
        if (!person.EmailVerified || person.Subject.Length == 0)
        {
            MatIdentityPendingLink.Clear(http);
            return ConnectPath + "?refused=" + CodeOf(person.EmailVerified ? ExternalRefusal.NotUsable
                : string.IsNullOrWhiteSpace(person.Email) ? ExternalRefusal.NoAddress
                : ExternalRefusal.Unconfirmed);
        }

        MatIdentityPendingLink.Store(http, person, ConnectKey(userId));
        return ConnectPath;
    }
}
