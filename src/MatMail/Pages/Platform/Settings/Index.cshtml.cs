using System.Globalization;
using System.Reflection;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Platform.Settings;

public class IndexModel(
    ActivityLogger log, CurrentUser currentUser, IStringLocalizer<SharedResource> l, ServerName serverName, SystemMailSetting systemMail,
    CertificateProvider certificates) : PageModel
{
    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The tab that was open when the form was sent (<c>data-open-tab</c>): it is open again afterwards.</summary>
    [BindProperty]
    public string? Tab { get; set; }

    /// <summary>What the servers show; it has a page of its own.</summary>
    public CertificateInfo? Certificate => certificates.Describe();

    public IReadOnlyList<SelectListItem> CultureItems => new[] { new SelectListItem("Deutsch", "de-DE"), new SelectListItem("English", "en-US") };
    public IReadOnlyList<SelectListItem> ThemeItems => new[]
    {
        new SelectListItem(l["System"].Value, "system"), new SelectListItem(l["Light"].Value, "light"), new SelectListItem(l["Dark"].Value, "dark"),
    };
    public IReadOnlyList<SelectListItem> AccentItems => ThemeService.AccentChoices(l).Select(a => new SelectListItem(a.Label, a.Key)).ToList();

    /// <summary>The accounts messages of MatMail can leave through, each with its tenant: its administrators read what is sent there.</summary>
    public IReadOnlyList<SelectListItem> SystemMailItems { get; private set; } = [];

    /// <summary>What stands below that choice: what becomes of the messages as it is now, else how to choose.</summary>
    public string SystemMailHelp { get; private set; } = string.Empty;

    public class InputModel
    {
        public string Hostname { get; set; } = "localhost";
        public int MaxUploadMb { get; set; }

        public bool SmtpEnabled { get; set; }
        public int SmtpPort { get; set; }
        public int SmtpSubmissionPort { get; set; }
        public int SmtpImplicitTlsPort { get; set; }
        public int SmtpMaxMessageSizeMb { get; set; }
        public int SmtpMaxRecipients { get; set; }
        public bool SmtpRequireTlsForAuth { get; set; }

        public bool ImapEnabled { get; set; }
        public int ImapPort { get; set; }
        public int ImapImplicitTlsPort { get; set; }
        public bool ImapRequireTls { get; set; }

        public bool QueueEnabled { get; set; }
        public string QueueRetryMinutes { get; set; } = string.Empty;
        public int QueueMaxAgeHours { get; set; }
        public bool QueueAllowDirectDelivery { get; set; }

        /// <summary>The account messages of MatMail itself leave through; null: chosen automatically. In the database, not in the file.</summary>
        public long? SystemMailAccountId { get; set; }
        public bool SyncEnabled { get; set; }
        public int SyncMaxParallel { get; set; }
        public bool PushEnabled { get; set; }

        public int ActivityLogDays { get; set; }
        public int TrashDays { get; set; }
        public int JunkDays { get; set; }
        public int SentQueueDays { get; set; }
        public int TransferLogDays { get; set; }
        public bool TransferLogSubjects { get; set; }

        public string TimeZone { get; set; } = "Europe/Berlin";
        public string Culture { get; set; } = "en-US";
        public string ThemeMode { get; set; } = "system";
        public string ThemeAccent { get; set; } = "default";
    }

    /// <summary>The server has no name of its own yet ("localhost"): mail programs, the certificate and other mail servers need one.</summary>
    public bool NameIsUnset => serverName.IsUnset;

    public string? SuggestedName => ServerName.PublicNameOf(Request.Host);

    /// <summary>
    /// The fields an environment variable sets, with its name. They show the value that holds and cannot be changed here; what stands in the file for them
    /// stays as it is.
    /// </summary>
    public IReadOnlyDictionary<string, string> Fixed { get; } = (
        from section in typeof(AppConfig).GetProperties()
        from value in section.PropertyType.GetProperties()
        from field in typeof(InputModel).GetProperties()
        where (field.Name == value.Name || field.Name == section.Name + value.Name) && AppConfigLoader.IsSetByEnvironment(section.Name, value.Name)
        select (field, section, value)).ToDictionary(f => "Input." + f.field.Name, f => $"MATMAIL__{f.section.Name}__{f.value.Name}");

    public async Task OnGetAsync()
    {
        Input = ToInput(AppConfigLoader.LoadFile(AppInfo.DataDir));
        Input.SystemMailAccountId = await systemMail.ChosenAsync(HttpContext.RequestAborted);
        ShowFixed();
        await LoadAccountsAsync();
    }

    private void ShowFixed()
    {
        TakeFixed(ToInput(AppConfigLoader.Load(AppInfo.DataDir)));
        foreach (string field in Fixed.Keys)
        {
            ModelState.Remove(field);
        }
    }

    private void TakeFixed(InputModel from)
    {
        foreach (PropertyInfo field in typeof(InputModel).GetProperties().Where(p => Fixed.ContainsKey("Input." + p.Name)))
        {
            field.SetValue(Input, field.GetValue(from));
        }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        ShowFixed();
        await LoadAccountsAsync();
        Validate();
        if (!ModelState.IsValid)
        {
            return Page();
        }

        AppConfig config = AppConfigLoader.LoadFile(AppInfo.DataDir);
        string nameBefore = config.Server.Hostname;
        TakeFixed(ToInput(config));
        Apply(config);
        try
        {
            AppConfigLoader.Save(AppInfo.DataDir, config);
            if (config.Server.Hostname != nameBefore)
            {
                serverName.Apply(config.Server.Hostname);   // a new name holds at once (mail servers, certificate); ports wait for the restart
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ModelState.AddModelError(string.Empty, l["The configuration file could not be written: {0}", ex.Message]);
            ShowFixed();
            return Page();
        }

        await systemMail.SaveAsync(Input.SystemMailAccountId);
        await log.InfoAsync(ActivityCategory.Admin, "Server settings were changed.", userId: currentUser.UserId);
        this.Notify(l["The settings were saved. Ports and server switches apply after a restart of the container."].Value);
        return RedirectToPage(null, null, null, fragment: Tab?.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') == true ? Tab : null);
    }

    private async Task LoadAccountsAsync()
    {
        IReadOnlyList<SystemMailChoice> choices = await systemMail.ChoicesAsync(HttpContext.RequestAborted);
        SystemMailItems = choices.Select(a => new SelectListItem($"{a.Address} – {a.Company}{Mark(a)}", a.Id.ToString(CultureInfo.InvariantCulture)))
            .Prepend(new SelectListItem(l["Automatic"].Value, string.Empty)).ToList();

        SystemMailChoice? chosen = choices.FirstOrDefault(a => a.Id == Input.SystemMailAccountId);
        SystemMailHelp = chosen is { Sends: false } ? l["Nothing goes out through this account. Choose another one."].Value
            : chosen is null && await systemMail.AutomaticFindsNoneAsync(HttpContext.RequestAborted)
                ? l["With several companies MatMail chooses no account by itself. Links to confirm an address go out directly then."].Value
            : l["Choose one only platform administrators can read."].Value;
    }

    private string Mark(SystemMailChoice account)
        => account.Sends ? string.Empty : $" ({(account.IsOn ? l["no outgoing server"].Value : l["switched off"].Value)})";

    private void Validate()
    {
        if (Input.SystemMailAccountId is long account && SystemMailItems.All(i => i.Value != account.ToString(CultureInfo.InvariantCulture)))
        {
            ModelState.AddModelError("Input.SystemMailAccountId", l["Choose one of the options."]);
        }

        if (string.IsNullOrWhiteSpace(Input.Hostname))
        {
            ModelState.AddModelError("Input.Hostname", l["The host name is required."]);
        }

        foreach ((string field, int port) in new[]
                 {
                     ("Input.SmtpPort", Input.SmtpPort), ("Input.SmtpSubmissionPort", Input.SmtpSubmissionPort), ("Input.SmtpImplicitTlsPort", Input.SmtpImplicitTlsPort),
                     ("Input.ImapPort", Input.ImapPort), ("Input.ImapImplicitTlsPort", Input.ImapImplicitTlsPort),
                 })
        {
            if (port is < 0 or > 65535)
            {
                ModelState.AddModelError(field, l["The port must be between 0 and 65535."]);
            }
        }

        if (Input.MaxUploadMb < 1 || Input.SmtpMaxMessageSizeMb < 1)
        {
            ModelState.AddModelError("Input.MaxUploadMb", l["Sizes must be at least 1 MB."]);
        }

        if (!ParseRetry(Input.QueueRetryMinutes, out _))
        {
            ModelState.AddModelError("Input.QueueRetryMinutes", l["Enter whole minutes, separated by commas."]);
        }

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(Input.TimeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            ModelState.AddModelError("Input.TimeZone", l["This time zone is unknown."]);
        }
    }

    private static bool ParseRetry(string text, out int[] minutes)
    {
        var parsed = new List<int>();
        foreach (string part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out int value) || value < 1)
            {
                minutes = Array.Empty<int>();
                return false;
            }

            parsed.Add(value);
        }

        minutes = parsed.Count == 0 ? new[] { 5, 15, 60, 240, 720 } : parsed.ToArray();
        return true;
    }

    private InputModel ToInput(AppConfig c) => new()
    {
        Hostname = c.Server.Hostname, MaxUploadMb = c.Server.MaxUploadMb,
        SmtpEnabled = c.Smtp.Enabled, SmtpPort = c.Smtp.Port, SmtpSubmissionPort = c.Smtp.SubmissionPort, SmtpImplicitTlsPort = c.Smtp.ImplicitTlsPort,
        SmtpMaxMessageSizeMb = c.Smtp.MaxMessageSizeMb, SmtpMaxRecipients = c.Smtp.MaxRecipients, SmtpRequireTlsForAuth = c.Smtp.RequireTlsForAuth,
        ImapEnabled = c.Imap.Enabled, ImapPort = c.Imap.Port, ImapImplicitTlsPort = c.Imap.ImplicitTlsPort, ImapRequireTls = c.Imap.RequireTls,
        QueueEnabled = c.Queue.Enabled, QueueRetryMinutes = string.Join(", ", c.Queue.RetryMinutes), QueueMaxAgeHours = c.Queue.MaxAgeHours, QueueAllowDirectDelivery = c.Queue.AllowDirectDelivery,
        SyncEnabled = c.Sync.Enabled, SyncMaxParallel = c.Sync.MaxParallel, PushEnabled = c.Push.Enabled,
        ActivityLogDays = c.Retention.ActivityLogDays, TrashDays = c.Retention.TrashDays, JunkDays = c.Retention.JunkDays, SentQueueDays = c.Retention.SentQueueDays,
        TransferLogDays = c.Retention.TransferLogDays, TransferLogSubjects = c.Retention.TransferLogSubjects,
        TimeZone = c.Display.TimeZone, Culture = c.Display.Culture, ThemeMode = c.Display.ThemeMode, ThemeAccent = c.Display.ThemeAccent,
    };

    private void Apply(AppConfig c)
    {
        c.Server.Hostname = Input.Hostname.Trim();
        c.Server.MaxUploadMb = Input.MaxUploadMb;
        c.Smtp.Enabled = Input.SmtpEnabled;
        c.Smtp.Port = Input.SmtpPort;
        c.Smtp.SubmissionPort = Input.SmtpSubmissionPort;
        c.Smtp.ImplicitTlsPort = Input.SmtpImplicitTlsPort;
        c.Smtp.MaxMessageSizeMb = Input.SmtpMaxMessageSizeMb;
        c.Smtp.MaxRecipients = Math.Max(1, Input.SmtpMaxRecipients);
        c.Smtp.RequireTlsForAuth = Input.SmtpRequireTlsForAuth;
        c.Imap.Enabled = Input.ImapEnabled;
        c.Imap.Port = Input.ImapPort;
        c.Imap.ImplicitTlsPort = Input.ImapImplicitTlsPort;
        c.Imap.RequireTls = Input.ImapRequireTls;
        c.Queue.Enabled = Input.QueueEnabled;
        ParseRetry(Input.QueueRetryMinutes, out int[] retry);
        c.Queue.RetryMinutes = retry;
        c.Queue.MaxAgeHours = Math.Max(1, Input.QueueMaxAgeHours);
        c.Queue.AllowDirectDelivery = Input.QueueAllowDirectDelivery;
        c.Sync.Enabled = Input.SyncEnabled;
        c.Sync.MaxParallel = Math.Clamp(Input.SyncMaxParallel, 1, 32);
        c.Push.Enabled = Input.PushEnabled;
        c.Retention.ActivityLogDays = Math.Max(1, Input.ActivityLogDays);
        c.Retention.TrashDays = Math.Max(0, Input.TrashDays);
        c.Retention.JunkDays = Math.Max(0, Input.JunkDays);
        c.Retention.SentQueueDays = Math.Max(1, Input.SentQueueDays);
        c.Retention.TransferLogDays = Math.Max(0, Input.TransferLogDays);
        c.Retention.TransferLogSubjects = Input.TransferLogSubjects;
        c.Display.TimeZone = Input.TimeZone.Trim();
        c.Display.Culture = Input.Culture;
        c.Display.ThemeMode = ThemeService.Modes.Contains(Input.ThemeMode) ? Input.ThemeMode : "system";
        c.Display.ThemeAccent = ThemeService.NormalizeAccent(Input.ThemeAccent) ?? "default";
    }
}
