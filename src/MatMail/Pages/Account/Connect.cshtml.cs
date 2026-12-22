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
/// The connection of the own account with MatIdentity. "Connect" in the profile sends the person there; they come back with a pending link that only their own
/// account can take (<see cref="MailIdentityUsers.ConnectKey"/>), and say yes here with their password. "Disconnect" asks for it as well.
/// </summary>
public class ConnectModel(
    AccountService account,
    TwoFactorService twoFactor,
    ExternalSignInService external,
    IdentitySessionService identitySessions,
    IStringLocalizer<SharedResource> l,
    ILogger<ConnectModel> logger) : PageModel
{
    private const string Profile = "/Account";

    [BindProperty]
    public IdentityInput Proof { get; set; } = new();

    public AccountView Me { get; private set; } = default!;

    /// <summary>The person of MatIdentity who waits for a yes; null: none, the page is about ending the connection.</summary>
    public MatIdentityPendingLink? Pending { get; private set; }

    /// <summary>What the person becomes here with the role MatIdentity has for them; null: nothing changes.</summary>
    public string? RoleThen => RoleText.OfPlatform(Pending?.Role, l);

    public async Task<IActionResult> OnGetAsync()
    {
        if (MailIdentityUsers.RefusalOf(Request.Query["refused"]) is var refusal and not ExternalRefusal.None)
        {
            return ToProfile(SignInPage.SentenceOf(refusal));
        }

        await LoadAsync();
        return Pending is not null || Me.Connected ? Page() : Redirect(Profile);
    }

    /// <summary>From the profile: on to MatIdentity, which sends the person back here (<see cref="MailIdentityUsers.Wrap"/>).</summary>
    public Task<IActionResult> OnPostStartAsync() => GoToIdentityAsync(askWho: false);

    /// <summary>It was the wrong account of MatIdentity: this time it has to ask.</summary>
    public Task<IActionResult> OnPostAnotherAsync() => GoToIdentityAsync(askWho: true);

    public async Task<IActionResult> OnPostConnectAsync()
    {
        await LoadAsync();
        if (Pending is null)
        {
            return ToProfile(ExternalSignInService.TimeIsOver);
        }

        // Before the link is taken: a typing mistake must not lose it.
        if (await twoFactor.ConfirmIdentityAsync(Me.Id, Proof.Answer(HttpContext)) is { } error)
        {
            return Again(error);
        }

        MatIdentityPendingLink? link = MatIdentityPendingLink.TakeFor(HttpContext, MailIdentityUsers.ConnectKey(Me.Id));
        if (link is null || identitySessions.HasEnded(link.SessionId, link.Subject))
        {
            return ToProfile(ExternalSignInService.TimeIsOver);
        }

        ExternalSignInResult result = await external.LinkAsync(Me.Id, MailIdentityUsers.PersonOf(link), HttpContext.ClientAddress());
        if (!result.Succeeded)
        {
            return ToProfile("This MatIdentity account belongs to another account here.");
        }

        this.Notify(l["Connected with MatIdentity."].Value);
        return Redirect(Profile);
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        await LoadAsync();
        if (!Me.Connected || !Me.SignsInWithPassword)
        {
            return RedirectToPage();
        }

        string? error = await twoFactor.ConfirmIdentityAsync(Me.Id, Proof.Answer(HttpContext))
            ?? await external.DisconnectAsync(Me.Id, byAdministrator: false, User.SessionToken(), HttpContext.ClientAddress());
        if (error is not null)
        {
            return Again(error);
        }

        this.Notify(l["Disconnected from MatIdentity."].Value);
        return Redirect(Profile);
    }

    public IActionResult OnPostCancel()
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect(Profile);
    }

    private async Task<IActionResult> GoToIdentityAsync(bool askWho)
    {
        await LoadAsync();
        if (!Me.IdentityEnabled || Me.Connected)
        {
            return Redirect(Profile);
        }

        var properties = new OpenIdConnectChallengeProperties { RedirectUri = MailIdentityUsers.ConnectPath };
        properties.Items[MailIdentityUsers.ConnectItem] = MailIdentityUsers.AccountKey(Me.Id);
        if (askWho)
        {
            properties.Prompt = OpenIdConnectPrompt.Login;
        }

        try
        {
            await HttpContext.ChallengeAsync(MatIdentitySignIn.Scheme, properties);
            return new EmptyResult();
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "MatIdentity is not reachable, the account cannot be connected");
            return ToProfile(SignInPage.DidNotWork);
        }
    }

    private async Task LoadAsync()
    {
        Me = await account.GetAsync();
        Pending = Me is { IdentityEnabled: true, Connected: false } && MatIdentityPendingLink.Peek(HttpContext) is { } link && link.Account == MailIdentityUsers.ConnectKey(Me.Id) ? link : null;
        Proof.Question = await twoFactor.AskIdentityAsync(Me.Id, User.SessionToken());
    }

    private RedirectResult ToProfile(string why)
    {
        this.Notify(l[why].Value, NoticeKind.Warn);
        return Redirect(Profile);
    }

    private PageResult Again(string error)
    {
        if (!Proof.TakeError(ModelState, nameof(Proof), error, l[error]))
        {
            this.NotifyNow(l[error].Value, NoticeKind.Danger);
        }

        return Page();
    }
}
