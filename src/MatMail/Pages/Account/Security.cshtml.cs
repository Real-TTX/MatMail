using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// The security page of the account: the authenticator app (set-up, recovery codes, turning it off) and the app passwords for mail
/// programs. Whatever is secret and shown only once (recovery codes, a new app password) is written into the response of the request
/// that created it and nowhere else: no redirect, no TempData, no cache.
/// </summary>
public class SecurityModel(
    TwoFactorService twoFactor,
    BrandingService branding,
    CurrentUser currentUser,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>Asked before a set-up starts.</summary>
    [BindProperty]
    public IdentityInput Start { get; set; } = new();

    /// <summary>The first code of the authenticator app, to finish the set-up.</summary>
    [BindProperty]
    public CodeInput Enrol { get; set; } = new();

    /// <summary>Asked before two-factor authentication is turned off.</summary>
    [BindProperty]
    public IdentityInput Disable { get; set; } = new();

    /// <summary>Asked before there are new recovery codes.</summary>
    [BindProperty]
    public IdentityInput Renew { get; set; } = new();

    [BindProperty]
    public AppPasswordInput NewAppPassword { get; set; } = new();

    /// <summary>Asked before there is a new app password: the password only, no code.</summary>
    [BindProperty]
    public IdentityInput AppPasswordProof { get; set; } = new();

    public class CodeInput
    {
        public string Code { get; set; } = string.Empty;
    }

    public class AppPasswordInput
    {
        public string Name { get; set; } = string.Empty;
    }

    public TwoFactorOverview Overview { get; private set; } = new(TwoFactorStatus.Off, null, 0, null);
    public IReadOnlyList<AppPassword> AppPasswords { get; private set; } = Array.Empty<AppPassword>();

    /// <summary>While a set-up is running: the secret to type, the address the QR code carries, and the QR code itself.</summary>
    public string? SetupSecret => Overview.PendingSecret is null ? null : string.Join(' ', Overview.PendingSecret.Chunk(4).Select(c => new string(c)));
    public string? SetupUri { get; private set; }
    public string? SetupQr { get; private set; }

    /// <summary>Shown once, right after they were created.</summary>
    public IReadOnlyList<string>? NewRecoveryCodes { get; private set; }
    public string? CreatedAppPassword { get; private set; }
    public string? CreatedAppPasswordName { get; private set; }

    /// <summary>They were held at this page until just now: everything is open again, and the page says where it goes on.</summary>
    public bool MayGoOn => NewRecoveryCodes is not null && currentUser.TwoFactorSetupRequired;

    public TwoFactorStatus Status => Overview.Status;

    /// <summary>The own company demands the second factor, or the one that is open right now does of its guests: until it is set up, everything leads to this page.</summary>
    public bool SetupRequired => Status.SetupRequired || OnlyVisited;

    /// <summary>It is the company they work in as a guest that demands it: at home they need none, so going there is a way on.</summary>
    public bool OnlyVisited => !Status.Required && !Status.Enabled && currentUser.TwoFactorSetupRequired;

    /// <summary>The company that demands it.</summary>
    public string? Demanding => OnlyVisited ? currentUser.TenantName : currentUser.HomeTenantName;

    public long? HomeId => currentUser.HomeTenantId;
    public string? HomeName => currentUser.HomeTenantName;

    /// <summary>App passwords make no sense before the second factor exists if the rules demand it: they would be a way around it.</summary>
    public bool CanCreateAppPasswords => !SetupRequired;

    /// <summary>The password of the account does not work in mail programs, or there is none.</summary>
    public bool NeedsAppPassword => Status.ProtocolsNeedAppPassword || !Start.Question.Password;

    /// <summary>There is no password to ask for, and the sign-in is too long ago: first that, then everything that needs a proof.</summary>
    public bool MustSignInAgain => Start.Question.SignInAgain;

    /// <summary>A part of the page that is folded away stands open when something in it was refused.</summary>
    public bool IsOpen(string form) => ModelState.Any(entry => entry.Key.StartsWith(form + ".", StringComparison.Ordinal) && entry.Value!.Errors.Count > 0);

    public async Task OnGetAsync()
    {
        await LoadAsync();
        if (Overview.PendingSecret is not null)
        {
            // The page shows the secret of a set-up that is running: the browser must not keep a copy.
            Response.Headers.CacheControl = "no-store";
        }
    }

    public async Task<IActionResult> OnPostStartAsync()
    {
        (string? error, _) = await twoFactor.StartEnrolmentAsync(UserId, Start.Password, HttpContext.ClientAddress(), User.SessionToken());
        return error is null ? RedirectToPage() : await RefusedAsync(Start, nameof(Start), error);
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        await twoFactor.CancelEnrolmentAsync(UserId);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostConfirmAsync()
    {
        (string? error, IReadOnlyList<string> codes) = await twoFactor.ConfirmEnrolmentAsync(UserId, Enrol.Code, User.SessionToken(), HttpContext.ClientAddress());
        if (error is not null)
        {
            await LoadAsync();
            Enrol.Code = string.Empty;
            AddError("Enrol.Code", error);
            return Page();
        }

        await LoadAsync();
        NewRecoveryCodes = codes;
        this.NotifyNow(l["Two-factor authentication is on. Your other sessions were signed out."].Value);
        return NoStore();
    }

    public async Task<IActionResult> OnPostRenewAsync()
    {
        (string? error, IReadOnlyList<string> codes) = await twoFactor.RegenerateRecoveryCodesAsync(UserId, Renew.Password, Renew.Code, HttpContext.ClientAddress(), User.SessionToken());
        if (error is not null)
        {
            return await RefusedAsync(Renew, nameof(Renew), error);
        }

        await LoadAsync();
        NewRecoveryCodes = codes;
        this.NotifyNow(l["The new recovery codes are valid; the old ones are not."].Value);
        return NoStore();
    }

    public async Task<IActionResult> OnPostDisableAsync()
    {
        string? error = await twoFactor.DisableAsync(UserId, Disable.Password, Disable.Code, HttpContext.ClientAddress(), User.SessionToken());
        if (error is not null)
        {
            return await RefusedAsync(Disable, nameof(Disable), error);
        }

        this.Notify(l["Two-factor authentication is off."].Value);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCreateAppPasswordAsync()
    {
        (string? error, string? password) = await twoFactor.CreateAppPasswordAsync(UserId, NewAppPassword.Name, AppPasswordProof.Password, HttpContext.ClientAddress(), User.SessionToken());
        if (error is not null)
        {
            return await RefusedAsync(AppPasswordProof, nameof(AppPasswordProof), error, "NewAppPassword.Name");
        }

        await LoadAsync();
        CreatedAppPassword = password;
        CreatedAppPasswordName = NewAppPassword.Name.Trim();
        NewAppPassword = new AppPasswordInput();
        ModelState.Clear();
        return NoStore();
    }

    public async Task<IActionResult> OnPostRevokeAppPasswordAsync(Guid token)
    {
        string? error = await twoFactor.RevokeAppPasswordAsync(UserId, token);
        this.Notify(error is null ? l["The app password was revoked."].Value : l[error].Value, error is null ? NoticeKind.Ok : NoticeKind.Danger);
        return RedirectToPage();
    }

    private long UserId => currentUser.UserId ?? 0;

    /// <summary>The page again. The error goes under the field it is about; what is not about the proof (a name that is missing, a set-up that is over) to <paramref name="otherField"/>.</summary>
    private async Task<IActionResult> RefusedAsync(IdentityInput proof, string form, string error, string? otherField = null)
    {
        await LoadAsync();
        if (!proof.TakeError(ModelState, form, error, l[error]))
        {
            if (otherField is null)
            {
                this.NotifyNow(l[error].Value, NoticeKind.Danger);   // nothing in the form is wrong: it was sent for something that is over
            }
            else
            {
                AddError(otherField, error);
            }
        }

        return Page();
    }

    private void AddError(string field, string error)
    {
        ModelState.Remove(field);
        ModelState.AddModelError(field, l[error]);
    }

    /// <summary>The page shows a secret: the browser must not keep a copy.</summary>
    private IActionResult NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    private async Task LoadAsync()
    {
        Overview = await twoFactor.GetOverviewAsync(UserId);
        AppPasswords = await twoFactor.ListAppPasswordsAsync(UserId);
        IdentityQuestion question = await twoFactor.AskIdentityAsync(UserId, User.SessionToken());
        Start.Question = AppPasswordProof.Question = question with { Code = false };
        Renew.Question = Disable.Question = question;
        if (Overview.PendingSecret is not null)
        {
            // The account name and the issuer are what the authenticator app shows next to the code.
            Brand brand = await branding.GetAsync(currentUser.HomeTenantId);
            string account = currentUser.AccountName ?? string.Empty;
            SetupUri = Totp.BuildUri(brand.Name ?? "MatMail", account, Overview.PendingSecret);
            SetupQr = QrCodes.ToSvg(SetupUri);
        }
    }
}
