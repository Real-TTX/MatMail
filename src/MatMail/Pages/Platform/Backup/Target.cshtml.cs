using System.ComponentModel.DataAnnotations;
using MatMail.Backup;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Pages.Admin;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Backup;

public class TargetModel(
    MatMailDbContext db, BackupService backups, SecretProtector secrets, KeptPassword kept, AppConfig config, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The password that was typed before the form came back (<see cref="KeptPassword"/>).</summary>
    [BindProperty]
    public string? HeldPassword { get; set; }

    public bool IsEdit => Id != 0;
    public BackupTarget? Target { get; private set; }

    /// <summary>Why the target that was tried does not work: it stays on the page, above the fields that have to change.</summary>
    public string? TestError { get; private set; }

    /// <summary>The shares the server offers, when they were asked for.</summary>
    public IReadOnlyList<string>? Shares { get; private set; }

    public IReadOnlyList<SelectListItem> KindItems { get; private set; } = Array.Empty<SelectListItem>();
    public bool HasStoredPassword => !string.IsNullOrEmpty(Target?.PasswordProtected);

    /// <summary>The folder of the data volume that backups may go to.</summary>
    public string DataBackupFolder => Path.Combine(config.DataDir, "backups");

    public class InputModel
    {
        [StringLength(200, ErrorMessage = AccountNames.TextTooLong)]
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = nameof(BackupTargetKind.Local);
        public bool IsActive { get; set; } = true;

        [StringLength(1000, ErrorMessage = AccountNames.TextTooLong)]
        public string? LocalFolder { get; set; }

        [StringLength(255, ErrorMessage = AccountNames.TextTooLong)]
        public string? Host { get; set; }

        [StringLength(255, ErrorMessage = AccountNames.TextTooLong)]
        public string? Share { get; set; }

        [StringLength(1000, ErrorMessage = AccountNames.TextTooLong)]
        public string? ShareFolder { get; set; }

        [StringLength(255, ErrorMessage = AccountNames.TextTooLong)]
        public string? Domain { get; set; }

        [StringLength(255, ErrorMessage = AccountNames.TextTooLong)]
        public string? Username { get; set; }
        public string? Password { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        LoadLists();
        if (!IsEdit)
        {
            Input.LocalFolder = DataBackupFolder;
            Input.ShareFolder = "matmail";
            return Page();
        }

        Target = await db.BackupTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == Id);
        if (Target is null)
        {
            return this.Gone(l, "Targets");
        }

        Input = new InputModel
        {
            Name = Target.Name,
            Kind = Target.Kind.ToString(),
            IsActive = Target.IsActive,
            LocalFolder = Target.Kind == BackupTargetKind.Local ? Target.Path : null,
            Host = Target.Host,
            Share = Target.Share,
            ShareFolder = Target.Kind == BackupTargetKind.Smb ? Target.Path : null,
            Domain = Target.Domain,
            Username = Target.Username,
        };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        LoadLists();
        Target = IsEdit ? await db.BackupTargets.FirstOrDefaultAsync(t => t.Id == Id) : null;
        if (IsEdit && Target is null)
        {
            return this.Gone(l, "Targets");
        }

        TakePasswordBack();
        Validate();
        if (!ModelState.IsValid)
        {
            return Page();
        }

        BackupTarget target = Target ?? new BackupTarget();
        if (Target is null)
        {
            db.BackupTargets.Add(target);
        }

        Apply(target);
        await db.SaveChangesAsync();

        // saved: say at once whether it works
        string? password = string.IsNullOrEmpty(Input.Password) ? null : Input.Password;
        StorageCheck check = await backups.CheckAsync(target, password, HttpContext.RequestAborted);
        target.LastCheckDate = DateTime.UtcNow;
        target.LastCheckOk = check.Ok;
        target.LastCheckMessage = check.Ok ? null : check.Message;
        await db.SaveChangesAsync();

        if (check.Ok)
        {
            this.Notify(l["The target was saved and works."].Value);
            return RedirectToPage("Targets");
        }

        // back on its page, which says why
        this.Notify(l["The target was saved, but it does not work yet."].Value, NoticeKind.Warn);
        return RedirectToPage(new { id = target.Id });
    }

    /// <summary>Tries what is in the form (nothing is saved).</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        LoadLists();
        Target = IsEdit ? await db.BackupTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == Id) : null;
        TakePasswordBack();
        Validate(forTest: true);
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var probe = new BackupTarget { PasswordProtected = Target?.PasswordProtected };
        Apply(probe);
        StorageCheck check = await backups.CheckAsync(probe, string.IsNullOrEmpty(Input.Password) ? null : Input.Password, HttpContext.RequestAborted);
        if (!check.Ok)
        {
            TestError = check.Message;
            return Page();
        }

        string free = check.FreeBytes is long bytes ? " " + string.Format(l["{0} free."].Value, Fmt.Size(bytes)) : string.Empty;
        this.NotifyNow(l["The connection works."].Value + free);
        return Page();
    }

    /// <summary>Lists the shares the server offers (for the field "Share").</summary>
    public async Task<IActionResult> OnPostSharesAsync()
    {
        LoadLists();
        Target = IsEdit ? await db.BackupTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == Id) : null;
        TakePasswordBack();
        if (string.IsNullOrWhiteSpace(Input.Host))
        {
            ModelState.AddModelError("Input.Host", l["The server is required."]);
        }

        if (!ModelState.IsValid || Input.Host is null)
        {
            return Page();
        }

        string? password = string.IsNullOrEmpty(Input.Password) ? secrets.Unprotect(Target?.PasswordProtected) : Input.Password;
        try
        {
            Shares = await SmbBackupStorage.ListSharesAsync(Input.Host.Trim(), Input.Domain, Input.Username, password, HttpContext.RequestAborted);
            if (Shares.Count == 0)
            {
                this.NotifyNow(l["The server offers no shares."].Value, NoticeKind.Warn);
            }
        }
        catch (BackupStorageException ex)
        {
            TestError = ex.Message;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        int plans = await db.BackupPlans.CountAsync(p => p.TargetId == Id);
        if (plans > 0)
        {
            this.Notify(plans == 1 ? l["A schedule uses this target. Change or delete it first."].Value : string.Format(l["{0} schedules use this target. Change or delete them first."].Value, plans), NoticeKind.Danger);
            return RedirectToPage(new { id = Id });
        }

        int deleted = await db.BackupTargets.Where(t => t.Id == Id).ExecuteDeleteAsync();
        if (deleted == 0)
        {
            return this.Gone(l, "Targets");
        }

        this.Notify(l["The target was deleted."].Value);
        return RedirectToPage("Targets");
    }

    private void TakePasswordBack()
        => (Input.Password, HeldPassword) = this.TakeBack(kept, l, "Input.Password", Input.Password, HeldPassword);

    private void Apply(BackupTarget target)
    {
        target.Name = Input.Name.Trim();
        target.IsActive = Input.IsActive;
        bool smb = Input.Kind == nameof(BackupTargetKind.Smb);
        target.Kind = smb ? BackupTargetKind.Smb : BackupTargetKind.Local;
        if (!smb)
        {
            target.Path = (Input.LocalFolder ?? string.Empty).Trim();
            target.Host = target.Share = target.Domain = target.Username = target.PasswordProtected = null;
            return;
        }

        target.Path = (Input.ShareFolder ?? string.Empty).Trim().Trim('/', '\\');
        target.Host = Input.Host?.Trim();
        target.Share = Input.Share?.Trim().Trim('/', '\\');
        target.Domain = string.IsNullOrWhiteSpace(Input.Domain) ? null : Input.Domain.Trim();
        target.Username = string.IsNullOrWhiteSpace(Input.Username) ? null : Input.Username.Trim();
        if (!string.IsNullOrEmpty(Input.Password))
        {
            target.PasswordProtected = secrets.Protect(Input.Password);
        }
    }

    private void Validate(bool forTest = false)
    {
        if (!forTest)
        {
            if (string.IsNullOrWhiteSpace(Input.Name))
            {
                ModelState.AddModelError("Input.Name", l["Name is required."]);
            }
            else if (db.BackupTargets.Any(t => t.Name == Input.Name.Trim() && t.Id != Id))
            {
                ModelState.AddModelError("Input.Name", l["A target with this name already exists."]);
            }
        }

        if (Input.Kind == nameof(BackupTargetKind.Smb))
        {
            if (string.IsNullOrWhiteSpace(Input.Host) || Input.Host.Trim().IndexOfAny([' ', '/', '\\']) >= 0)
            {
                ModelState.AddModelError("Input.Host", l["Enter the name or the address of the server, e.g. nas.local."]);
            }

            if (string.IsNullOrWhiteSpace(Input.Share) || Input.Share.Trim().Trim('/', '\\').IndexOfAny(['/', '\\']) >= 0)
            {
                ModelState.AddModelError("Input.Share", l["Enter the name of the share, e.g. backups."]);
            }

            if ((Input.ShareFolder ?? string.Empty).Split('/', '\\').Any(s => s is ".." or "."))
            {
                ModelState.AddModelError("Input.ShareFolder", l["The folder must not contain “..”."]);
            }

            if (!string.IsNullOrWhiteSpace(Input.Username) && string.IsNullOrEmpty(Input.Password) && string.IsNullOrEmpty(Target?.PasswordProtected))
            {
                ModelState.AddModelError("Input.Password", l["The password is required."]);
            }

            return;
        }

        string? problem = LocalTargetPolicy.Check(Input.LocalFolder, config.DataDir) switch
        {
            LocalTargetProblem.Missing => l["The folder is missing."].Value,
            LocalTargetProblem.NotAbsolute => l["The folder must be a full path, e.g. /backups."].Value,
            LocalTargetProblem.Dots => l["The folder must not contain “..”."].Value,
            LocalTargetProblem.InsideDataVolume => string.Format(l["Inside the data folder, only {0} works."].Value, DataBackupFolder),
            _ => null,
        };
        if (problem is not null)
        {
            ModelState.AddModelError("Input.LocalFolder", problem);
        }
    }

    private void LoadLists()
        => KindItems =
        [
            new SelectListItem(l["Folder of this server"].Value, nameof(BackupTargetKind.Local)),
            new SelectListItem(l["Network share (SMB)"].Value, nameof(BackupTargetKind.Smb)),
        ];
}
