using MatMail.Platform;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace MatMail.Pages.Account;

/// <summary>
/// The web sign-in: the e-mail (or the username of somebody who has one) and the password, then the code, when two-factor authentication is on. With
/// MatIdentity configured (<c>MATIDENTITY_AUTHORITY</c>) a visit goes straight on to MatIdentity; the local form stays reachable with <c>?local=1</c> (the way
/// in for an administrator when MatIdentity is down). <c>?signedOut=1</c> (back from the sign-out there), <c>?ssoError=1</c> (it failed) and <c>?refused=</c>
/// (the person did not come in, see <see cref="ExternalRefusal"/>) do not go on. <c>?again=1</c> does so in any case, also for somebody who is signed in, and
/// has MatIdentity ask who it is: another account, or a fresh sign-in (<see cref="TwoFactorService.SignInAgainMessage"/>).
/// <c>?link=1</c>: a person of MatIdentity has the address of an account here (<see cref="MatIdentityPendingLink"/>); the sign-in of exactly that
/// account (with its code, when it has a second factor) links it, another account links nothing, "Cancel" forgets the link.
/// </summary>
public class LoginModel(
    SignInService signIn,
    MailIdentityUsers identityUsers,
    TwoFactorTicket ticket,
    AccountNames names,
    BrandingService branding,
    MembershipService members,
    CurrentUser current,
    MatPlatformSettings platform,
    IStringLocalizer<SharedResource> l,
    ILogger<LoginModel> logger) : PageModel
{
    /// <summary>The short name of a tenant (from /t/name): the page is its page, and the session starts there if the person belongs to it.</summary>
    [BindProperty(SupportsGet = true, Name = "t")]
    public string? TenantName { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public class InputModel
    {
        public string LoginName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public bool Remember { get; set; } = true;
    }

    /// <summary>The sign-in through MatIdentity is configured.</summary>
    public bool IdentityEnabled => platform.IdentityEnabled;

    /// <summary><c>?local=1</c>: the local form, also when MatIdentity is configured.</summary>
    public bool Local { get; private set; }

    /// <summary><c>?refused=…</c>: MatIdentity knows the person, MatMail does not let them in.</summary>
    public ExternalRefusal Refusal { get; private set; }

    /// <summary>What went wrong at MatIdentity (a key): it did not let the person in, it failed, or it cannot be reached.</summary>
    public string? Trouble { get; private set; }

    /// <summary>Why the local sign-in was refused, in the language of the page.</summary>
    public string? Error { get; private set; }

    /// <summary>A person of MatIdentity waits for an account here to be linked by its own sign-in (null: none, or it expired).</summary>
    public MatIdentityPendingLink? PendingLink { get; private set; }

    /// <summary>What the person becomes here with the role MatIdentity has for them; null: nothing changes.</summary>
    public string? RoleThen => RoleText.OfPlatform(PendingLink?.Role, l);

    /// <summary><c>?link=1</c> without a pending link: the ten minutes are over.</summary>
    public bool LinkExpired { get; private set; }

    /// <summary>Somebody signs in with a username: the form mentions it only then.</summary>
    public bool UsernamesInUse { get; private set; }

    /// <summary>The local form is shown: always without MatIdentity, with it only on <c>?local=1</c>.</summary>
    public bool ShowLocalForm => !IdentityEnabled || Local;

    /// <summary>Starts the sign-in at MatIdentity. Whoever has turned back from the code it asked for is asked who they are.</summary>
    public string IdentitySignInUrl => SignInPage.Address(_codePending ? SignInPage.Again : null, TenantName, ReturnUrl);

    /// <summary>The same, but MatIdentity asks who it is: without that it would send the same person again.</summary>
    public string AnotherAccountUrl => SignInPage.Address(SignInPage.Again, TenantName, ReturnUrl);

    /// <summary>The local form. Whoever is told to connect their account in the profile lands there.</summary>
    public string LocalSignInUrl => SignInPage.Address(SignInPage.Local, TenantName, Refusal == ExternalRefusal.Exists ? "/Account" : ReturnUrl);

    private bool IsSignedIn => User.Identity?.IsAuthenticated == true;

    /// <summary>MatIdentity has let the person in, and the code of their second factor is still to come.</summary>
    private bool _codePending;

    public async Task<IActionResult> OnGetAsync()
    {
        ReadFlags();
        bool again = IdentityEnabled && QueryFlag("again");
        if (IsSignedIn && !again)
        {
            return await GoOnAsync();
        }

        // Automatic sign-in: straight on to MatIdentity, no local form in the way.
        bool straightOn = IdentityEnabled && !Local && Trouble is null && !QueryFlag("signedOut");
        _codePending = ticket.Read(HttpContext) is { IdentityToken: not null };
        if (straightOn && _codePending && !again)
        {
            return RedirectToPage("/Account/TwoFactor", new { t = TenantName });
        }

        if (straightOn || again)
        {
            if (await GoToIdentityAsync(again))
            {
                return new EmptyResult();
            }

            // Its configuration cannot be read: MatIdentity is not reachable, the local form is the way in.
            Local = true;
            Trouble = SignInPage.DidNotWork;
            if (IsSignedIn)
            {
                return await GoOnAsync();
            }
        }

        await PrepareAsync();
        Input.LoginName = PendingLink?.Email ?? string.Empty;   // the address the account was found by
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        // A posted form is the local sign-in; after an error it shows the form again.
        ReadFlags();
        Local = true;

        // The company of this page says which directory may know somebody who is new here.
        Brand? company = await branding.FindBySlugAsync(TenantName, HttpContext.RequestAborted);
        SignInOutcome result = await signIn.ValidateCredentialsAsync(Input.LoginName, Input.Password, HttpContext.ClientAddress(), companyId: company?.TenantId);
        if (!result.Succeeded)
        {
            Error = l[result.Status switch
            {
                SignInStatus.LockedOut => SignInService.LockedMessage,
                SignInStatus.Disabled => SignInService.NotActiveMessage,
                _ => Texts.TextKey("The e-mail or the password is wrong."),
            }].Value;
            Input.Password = string.Empty;
            await PrepareAsync();
            return Page();
        }

        // The company of this page, else the one whose mailbox address was typed. Whoever does not belong there starts at home.
        long? companyId = company?.TenantId ?? result.CompanyId;
        if (result.SecondFactorPending)
        {
            // The password is right. The session only comes into being after the code: until then a ticket (five minutes, readable
            // by the server only) is all the browser holds.
            ticket.Issue(HttpContext, new PendingSignIn(result.User!.Id, Input.Remember, SafeReturnUrl(), TenantName, CompanyId: companyId));
            return RedirectToPage("/Account/TwoFactor", new { t = TenantName });
        }

        // A pending link of MatIdentity counts for exactly the account that matched; it is gone either way.
        bool notConnected = MailIdentityUsers.WaitsForAnother(HttpContext, result.User!.Id);
        MatIdentityPendingLink? link = await identityUsers.LinkPendingAsync(HttpContext, result.User!, HttpContext.RequestAborted);
        long startedIn = await signIn.SignInAsync(result.User!, Input.Remember, link?.IdToken, link?.SessionId, companyId);
        if (link is not null)
        {
            this.Notify(l["Connected with MatIdentity."].Value);
        }
        else if (notConnected)
        {
            this.Notify(l[SignInPage.BelongsToAnother].Value, NoticeKind.Warn);
        }

        // Bound to two-factor authentication without having set it up: straight to the set-up (the rest of the site is closed to them anyway).
        return result.TwoFactor is { SetupRequired: true } ? Redirect(TwoFactorSetupMiddleware.SecurityPath)
            : company is not null && startedIn != company.TenantId ? Redirect(SignInPage.Address(null, TenantName, ReturnUrl))   // this page says so and sends them on
            : LocalRedirect(SafeReturnUrl());
    }

    /// <summary>"Cancel" on <c>?link=1</c>: the account is not linked, the pending link is forgotten.</summary>
    public IActionResult OnPostCancelLink()
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect(LocalSignInUrl);
    }

    /// <summary>
    /// Nothing to do here for somebody who is signed in, but something to tell them: that MatIdentity did not work out, that the account they chose there needs
    /// its own sign-in first, or that the company whose page it was is none of theirs.
    /// </summary>
    private async Task<IActionResult> GoOnAsync()
    {
        if (Trouble is not null)
        {
            Warn(l[Trouble].Value);
            return Redirect("/Account");
        }

        if (MailIdentityUsers.WaitsForAnother(HttpContext, current.UserId ?? 0))
        {
            MatIdentityPendingLink.Clear(HttpContext);
            Warn(string.Format(l[SignInPage.StillSignedIn].Value, current.AccountName));
        }

        Brand? company = await branding.FindBySlugAsync(TenantName, HttpContext.RequestAborted);
        if (company is not null && company.TenantId != current.TenantId && current.Companies.All(c => c.Id != company.TenantId))
        {
            if ((await members.ListOffersAsync()).Any(offer => offer.TenantId == company.TenantId))
            {
                return Redirect("/Account/Companies");   // they are invited: that page asks for the answer
            }

            Warn(string.Format(l["You do not belong to {0}."].Value, company.TenantName));
        }

        return LocalRedirect(SafeReturnUrl());
    }

    /// <summary>
    /// What the page before had to say stays in front: that the last recovery code is used up is said only once, and nobody has seen it yet when the sign-in ends here.
    /// </summary>
    private void Warn(string sentence)
        => this.Notify(TempData.Peek(NoticeExtensions.TextKey) is string { Length: > 0 } before ? before + " " + sentence : sentence, NoticeKind.Warn);

    /// <summary>Sends the browser to MatIdentity; false: it cannot be reached.</summary>
    private async Task<bool> GoToIdentityAsync(bool again)
    {
        // The company of this page goes along: the session starts there.
        var properties = new OpenIdConnectChallengeProperties { RedirectUri = SafeReturnUrl() };
        properties.Items[MailIdentityUsers.CompanyItem] = TenantName;
        if (again)
        {
            properties.Prompt = OpenIdConnectPrompt.Login;
        }

        if (current is { UserId: long user, TenantId: long open })
        {
            properties.Items[MailIdentityUsers.OpenItem] = MailIdentityUsers.OpenKey(user, open);   // signing in again changes nothing about where they work
        }

        try
        {
            await HttpContext.ChallengeAsync(MatIdentitySignIn.Scheme, properties);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "MatIdentity is not reachable, the local sign-in form is shown");
            return false;
        }
    }

    private void ReadFlags()
    {
        Local = QueryFlag("local");
        Refusal = QueryFlag("unverified") ? ExternalRefusal.Unconfirmed : MailIdentityUsers.RefusalOf(Request.Query["refused"]);
        Trouble = Refusal != ExternalRefusal.None ? SignInPage.SentenceOf(Refusal) : QueryFlag("ssoError") ? SignInPage.DidNotWork : null;
        PendingLink = MatIdentityPendingLink.Peek(HttpContext) is { } link && MailIdentityUsers.IsForSignIn(link) ? link : null;
        LinkExpired = PendingLink is null && QueryFlag("link");
    }

    /// <summary>A flag in the query: <c>1</c> or <c>true</c>.</summary>
    private bool QueryFlag(string name) => Request.Query[name].ToString() is "1" or "true" or "True";

    /// <summary>What the page needs when it is shown.</summary>
    private async Task PrepareAsync()
    {
        UsernamesInUse = ShowLocalForm && await names.UsernamesInUseAsync(HttpContext.RequestAborted);
        ViewData["Brand"] = await branding.FindBySlugAsync(TenantName, HttpContext.RequestAborted);
    }

    private string SafeReturnUrl() => Url.WayBack(ReturnUrl);
}
