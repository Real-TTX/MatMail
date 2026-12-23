using MatMail.Platform;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// The second step of the sign-in: after a right password, the code of the authenticator app (or a recovery code). The page opens
/// with the ticket the password page handed out; without it there is nothing to do here.
/// </summary>
public class TwoFactorModel(TwoFactorService twoFactor, TwoFactorTicket ticket, SignInService signIn, MailIdentityUsers identityUsers, IdentitySessionService identitySessions, BrandingService branding, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The short name of the tenant whose sign-in page it was: it stays when the ticket is gone.</summary>
    [BindProperty(SupportsGet = true, Name = "t")]
    public string? TenantName { get; set; }

    /// <summary>Where "Back" leads: the sign-in page the person came from. It does not go straight on to MatIdentity, which would send them here again.</summary>
    public string BackUrl { get; private set; } = SignInPage.Path;

    public class InputModel
    {
        public string Code { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        // Somebody who is signed in may be here, too: they are signing in again.
        PendingSignIn? pending = ticket.Read(HttpContext);
        if (pending is null)
        {
            return User.Identity?.IsAuthenticated == true ? LocalRedirect("/") : StartOver();
        }

        await ApplyBrandAsync(pending);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        PendingSignIn? pending = ticket.Read(HttpContext);
        if (pending is null)
        {
            return StartOver();
        }

        // Signed out at MatIdentity (back-channel logout) while the code was still to come: this ticket makes no session any more.
        if (pending.IdentityToken is not null && identitySessions.HasEnded(pending.IdentitySessionId, pending.UserId, pending.IssuedUtc))
        {
            ticket.Clear(HttpContext);
            return StartOver();
        }

        SecondStepOutcome outcome = await twoFactor.VerifyLoginAsync(pending.UserId, Input.Code, HttpContext.ClientAddress(), HttpContext.RequestAborted);
        if (outcome.User is null)
        {
            // A refused code is not kept in the field.
            ModelState.Remove("Input.Code");
            Input.Code = string.Empty;
            ModelState.AddModelError("Input.Code", outcome.Result.Status == SecondFactorStatus.LockedOut
                ? l[SignInService.LockedMessage]
                : l[TwoFactorService.WrongCodeMessage]);
            await ApplyBrandAsync(pending);
            return Page();
        }

        ticket.Clear(HttpContext);

        // Password and code are right: now a pending link of MatIdentity to exactly this account is made (never before the code).
        bool notConnected = MailIdentityUsers.WaitsForAnother(HttpContext, outcome.User.Id);
        MatIdentityPendingLink? link = await identityUsers.LinkPendingAsync(HttpContext, outcome.User, HttpContext.RequestAborted);
        long startedIn = await signIn.SignInAsync(
            outcome.User,
            pending.Remember,
            link is null ? pending.IdentityToken : link.IdToken,
            link is null ? pending.IdentitySessionId : link.SessionId,
            pending.CompanyId);

        if (link is not null)
        {
            this.Notify(l["Connected with MatIdentity."].Value);
        }
        else if (notConnected)
        {
            this.Notify(l[SignInPage.BelongsToAnother].Value, NoticeKind.Warn);
        }

        if (outcome.Result.UsedRecoveryCode)
        {
            this.Notify(
                outcome.Result.RecoveryCodesLeft == 0
                    ? l["You signed in with your last recovery code. Create new ones under Security in your account."].Value
                    : string.Format(l["You signed in with a recovery code. Recovery codes left: {0}. You can create new ones under Security in your account."].Value, outcome.Result.RecoveryCodesLeft),
                NoticeKind.Warn);
        }

        // The sign-in page says that the person does not belong to the company it was for, and sends them on.
        Brand? company = await branding.FindBySlugAsync(pending.TenantSlug, HttpContext.RequestAborted);
        string next = !string.IsNullOrEmpty(pending.ReturnUrl) && Url.IsLocalUrl(pending.ReturnUrl) ? pending.ReturnUrl : "/";
        return company is not null && startedIn != company.TenantId ? Redirect(SignInPage.Address(null, pending.TenantSlug, next)) : LocalRedirect(next);
    }

    /// <summary>
    /// No ticket (or an old one): the sign-in starts again. The page stays instead of going on to MatIdentity, or the person would read this only after they
    /// have come in.
    /// </summary>
    private IActionResult StartOver()
    {
        this.Notify(l["The sign-in took too long. Please start again."].Value, NoticeKind.Warn);
        return Redirect(SignInPage.Address(SignInPage.SignedOut, TenantName));
    }

    private async Task ApplyBrandAsync(PendingSignIn pending)
    {
        ViewData["Brand"] = await branding.FindBySlugAsync(pending.TenantSlug, HttpContext.RequestAborted);
        BackUrl = SignInPage.Address(pending.IdentityToken is null ? null : SignInPage.SignedOut, pending.TenantSlug, pending.ReturnUrl);
    }
}
