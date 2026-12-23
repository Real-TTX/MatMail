using MatMail.Backup;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>The first start: create the first administrator, or restore the backup of another installation instead.</summary>
[DisableRequestSizeLimit]
public class SetupModel(
    SetupService setup,
    SignInService signIn,
    RestorePreparation preparation,
    BackupService backups,
    ServerName serverName,
    IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The id of a backup that was uploaded to restore it instead of setting up.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Upload { get; set; }

    [BindProperty]
    public RestoreInput Restore { get; set; } = new();

    public class RestoreInput
    {
        public string? Passphrase { get; set; }
    }

    public BackupInfo? UploadInfo { get; private set; }
    public bool UploadEncrypted { get; private set; }

    /// <summary>Why the file is no backup that can be opened, and why this version cannot restore it: as the backup says it, the page shows its own words.</summary>
    public string? UploadError { get; private set; }
    public string? UploadProblem { get; private set; }
    public bool HasUpload { get; private set; }
    public PreparationStatus Preparation => preparation.Status;
    public IReadOnlyDictionary<string, string> Texts => Pages.Platform.Backup.BackupTexts.For(l);

    public class InputModel
    {
        public string TenantName { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public bool CreateMailbox { get; set; }
        public string Password { get; set; } = string.Empty;
        public string PasswordRepeat { get; set; } = string.Empty;
    }

    public void OnGet() => LoadUpload(passphrase: null);

    /// <summary>A backup file as the body of the request (see the restore page of the administration).</summary>
    public async Task<IActionResult> OnPostUploadAsync(string? name, CancellationToken cancel)
    {
        try
        {
            (Guid id, long bytes, bool encrypted) = await preparation.SaveUploadAsync(Request.Body, name, cancel);
            return new JsonResult(new { id = id.ToString("N"), bytes, encrypted });
        }
        catch (BackupCorruptException ex)
        {
            // the script shows the answer below the file as it is
            return new ContentResult { Content = LogTexts.Show(ex.Message, l), ContentType = "text/plain; charset=utf-8", StatusCode = StatusCodes.Status400BadRequest };
        }
    }

    public IActionResult OnGetStatus() => Pages.Platform.Backup.BackupStatus.Json(backups, preparation, downloads: null, token: null, l);

    public IActionResult OnPostCheck()
    {
        LoadUpload(Restore.Passphrase);
        return Page();
    }

    public IActionResult OnPostRestore()
    {
        LoadUpload(Restore.Passphrase);
        if (!HasUpload || UploadProblem is not null)
        {
            return Page();
        }

        if (UploadEncrypted && string.IsNullOrEmpty(Restore.Passphrase))
        {
            ModelState.AddModelError("Restore.Passphrase", l["The backup is encrypted. Enter the passphrase."]);
            return Page();
        }

        // an empty installation has nothing to save first; the outgoing mail of the backup is held like always
        var request = new RestoreRequest(null, null, Guid.ParseExact(Upload!, "N"), string.IsNullOrEmpty(Restore.Passphrase) ? null : Restore.Passphrase, SafetyBackup: false, HoldOutboundQueue: true, VerifyFirst: true, "setup");
        if (!preparation.Start(request))
        {
            ModelState.AddModelError(string.Empty, l["Something else is running. Wait until it is done."]);
            return Page();
        }

        return RedirectToPage(new { Upload });
    }

    public IActionResult OnPostDiscard()
    {
        if (Guid.TryParseExact(Upload, "N", out Guid id))
        {
            preparation.DiscardUpload(id);
        }

        preparation.Reset();
        return RedirectToPage();
    }

    public IActionResult OnPostReset()
    {
        preparation.Reset();
        return RedirectToPage(new { Upload });
    }

    private void LoadUpload(string? passphrase)
    {
        if (string.IsNullOrEmpty(Upload))
        {
            return;
        }

        if (!Guid.TryParseExact(Upload, "N", out Guid id) || preparation.FindUpload(id) is not { } path)
        {
            UploadError = l["The uploaded file is gone. Upload it again."].Value;
            return;
        }

        HasUpload = true;
        UploadEncrypted = BackupFiles.IsEncrypted(path);
        if (UploadEncrypted && string.IsNullOrEmpty(passphrase))
        {
            return;
        }

        try
        {
            using BackupArchive archive = BackupArchive.Open(path, passphrase);
            UploadInfo = archive.Describe();
            UploadProblem = preparation.WhyNotRestorable(archive);
        }
        catch (Exception ex) when (ex is BackupPassphraseException or BackupCorruptException)
        {
            UploadError = ex.Message;
        }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(Input.TenantName))
        {
            ModelState.AddModelError("Input.TenantName", l["Name is required."]);
        }

        if (string.IsNullOrWhiteSpace(Input.DisplayName))
        {
            ModelState.AddModelError("Input.DisplayName", l["Name is required."]);
        }

        if (string.IsNullOrWhiteSpace(Input.Email))
        {
            ModelState.AddModelError("Input.Email", l[UserService.EmailMissing]);
        }
        else if (!MailAddresses.IsValid(Input.Email))
        {
            ModelState.AddModelError("Input.Email", l[AccountNames.EmailInvalid]);
        }

        string? passwordError = SignInService.ValidatePasswordStrength(Input.Password);
        if (passwordError is not null)
        {
            ModelState.AddModelError("Input.Password", l[passwordError]);
        }
        else if (Input.Password != Input.PasswordRepeat)
        {
            ModelState.AddModelError("Input.PasswordRepeat", l["The passwords do not match."]);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        (long? userId, string? error) = await setup.CreateFirstAdministratorAsync(Input.TenantName, Input.DisplayName, Input.Email, Input.CreateMailbox, Input.Password);
        if (userId is null)
        {
            ModelState.AddModelError(UserService.FieldOf(error) == nameof(UserInput.Email) ? "Input.Email" : string.Empty, l[error!]);
            return Page();
        }

        // The administrator signs in like everybody will from now on: with what was just typed.
        SignInOutcome signedIn = await signIn.ValidateCredentialsAsync(Input.Email, Input.Password, HttpContext.ClientAddress());
        if (signedIn.User is not { } user)
        {
            return Redirect(SignInPage.Address());
        }

        await signIn.SignInAsync(user);
        await serverName.LearnFromAsync(Request, user.Id);
        return Redirect("/Admin");   // the next steps stand there; an empty mail client helps nobody
    }
}
