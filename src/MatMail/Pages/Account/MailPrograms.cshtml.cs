using MatMail.Configuration;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// What somebody types into Outlook, Thunderbird, Apple Mail or a phone: with which name and password, and where the servers are. Mail programs know one
/// company only, the one the account belongs to: the page says what is true there, also while another one is open.
/// </summary>
public class MailProgramsModel(
    AppConfig config,
    AccountService account,
    MailboxAccessService access,
    CertificateProvider certificates,
    TwoFactorService twoFactor,
    ServerName serverName,
    CurrentUser current,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>A port and how the connection to it is protected.</summary>
    public sealed record Endpoint(string Protocol, int Port, string Security);

    /// <summary>The name of the server, or – while none is set – the one this page was opened under (never "localhost" for a phone).</summary>
    public string Host => serverName.ForRequest(Request);

    /// <summary>The ways in, the best one first: encrypted from the start.</summary>
    public IReadOnlyList<Endpoint> Imap { get; } = !config.Imap.Enabled ? [] : Open("IMAP", config.Imap.ImplicitTlsPort, config.Imap.Port);
    public IReadOnlyList<Endpoint> Smtp { get; } = !config.Smtp.Enabled ? [] : Open("SMTP", config.Smtp.ImplicitTlsPort, config.Smtp.SubmissionPort);
    public IReadOnlyList<Endpoint> OtherPorts => [.. Imap.Skip(1), .. Smtp.Skip(1)];

    public AccountView Me { get; private set; } = default!;

    /// <summary>What a mail program signs in with: the e-mail of the account, else the username.</summary>
    public string AccountName => Me.Email ?? Me.Username ?? string.Empty;

    /// <summary>The main address of the own mailbox; null: the person only opens mailboxes of others.</summary>
    public string? Address { get; private set; }

    public bool HasMailbox { get; private set; }

    /// <summary>Whoever creates mailboxes has nobody to ask for one.</summary>
    public bool CreatesMailboxes => current.Can(Permissions.MailboxesManage);

    /// <summary>
    /// The password of the account does not work in mail programs, or there is none: two-factor authentication is on or required (they cannot ask for a
    /// code), or MatIdentity is the only way in.
    /// </summary>
    public bool NeedsAppPassword { get; private set; }

    public string Password => NeedsAppPassword ? l["An app password"].Value
        : Me.DirectoryName is { } directory ? string.Format(l["Your password from the directory {0}"].Value, directory)
        : l["Your MatMail password"].Value;

    /// <summary>What else one has to know, only as far as it is true for this person and this server.</summary>
    public IReadOnlyList<string> Notes { get; private set; } = [];

    public async Task OnGetAsync()
    {
        Me = await account.GetAsync();
        IReadOnlyList<MailboxAccessRow> mailboxes = (await access.ListMineAsync()).FirstOrDefault(c => c.Company.IsHome)?.Mailboxes ?? [];
        HasMailbox = mailboxes.Count > 0;
        Address = mailboxes.FirstOrDefault(m => m.Reason == AccessReason.Own)?.Addresses.FirstOrDefault();
        NeedsAppPassword = !Me.SignsInWithPassword || (await twoFactor.GetStatusAsync(Me.Id)).ProtocolsNeedAppPassword;

        var notes = new List<string>();
        if (mailboxes.Any(m => m.Reason != AccessReason.Own))
        {
            notes.Add(l["Shared mailboxes are in the folder “Shared”."].Value);
        }

        if (certificates.Describe() is not { IsSelfSigned: false })
        {
            notes.Add(l["Your mail program asks once whether to trust this server."].Value);
        }

        if (current.Companies.Count > 1)
        {
            notes.Add(string.Format(l["Mail programs open your mailboxes in {0} only."].Value, Me.HomeCompany));
        }

        Notes = notes;
    }

    private static Endpoint[] Open(string protocol, int tls, int startTls)
        => new[] { new Endpoint(protocol, tls, "SSL/TLS"), new Endpoint(protocol, startTls, "STARTTLS") }.Where(e => e.Port != 0).ToArray();
}
