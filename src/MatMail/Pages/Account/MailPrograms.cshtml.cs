using MatMail.Configuration;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Account;

/// <summary>The settings for Outlook, Thunderbird, Apple Mail and phones: this server's names, ports and the user's login.</summary>
public class MailProgramsModel(AppConfig config, CurrentUser currentUser, CertificateProvider certificates, TwoFactorService twoFactor, ServerName serverName) : PageModel
{
    /// <summary>The name of the server, or – while none is set – the one this page was opened under (never "localhost" for a phone).</summary>
    public string Host => serverName.ForRequest(Request);

    /// <summary>What a program signs in with: the e-mail of the account, else the username.</summary>
    public string AccountName => currentUser.AccountName ?? string.Empty;

    /// <summary>Two-factor authentication is on or required: mail programs cannot ask for a code, so they need an app password instead of the password.</summary>
    public bool NeedsAppPassword { get; private set; }

    public bool ImapEnabled => config.Imap.Enabled;
    public int ImapTlsPort => config.Imap.ImplicitTlsPort;
    public int ImapStartTlsPort => config.Imap.Port;

    public bool SmtpEnabled => config.Smtp.Enabled;
    public int SmtpTlsPort => config.Smtp.ImplicitTlsPort;
    public int SmtpSubmissionPort => config.Smtp.SubmissionPort;

    public bool SelfSignedCertificate => certificates.Describe() is not { IsSelfSigned: false };

    public async Task OnGetAsync()
    {
        NeedsAppPassword = (await twoFactor.GetStatusAsync(currentUser.UserId ?? 0)).ProtocolsNeedAppPassword;
    }
}
