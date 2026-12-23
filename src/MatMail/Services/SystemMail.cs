using System.Globalization;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.MailServer.Outbound;
using MatMail.Messaging;
using MatMail.Versioning;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MimeKit.Utils;

namespace MatMail.Services;

/// <summary>
/// Messages MatMail writes itself, plain text, in the language of the person (the caller has the words). What goes out leaves no trace here: the
/// queue, the sent folders, the transfer log and the activity log of a tenant are read by its administrators, and a link that lies there would let
/// them confirm the address of somebody else.
/// </summary>
public sealed class SystemMail
{
    public const string LinkNotSent = "The link could not be sent. Tell your administrator.";

    // … and what a platform administrator reads, who is that administrator:
    public static readonly string LinkNeedsAccount = Texts.TextKey("The link could not be sent. Choose an account for messages of MatMail in the server settings.");
    public static readonly string LinkAccountFails = Texts.TextKey("The link could not be sent. Check the account for messages of MatMail in the server settings.");

    private const int MaxNameLength = 60;
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(20);

    private readonly IServiceScopeFactory _scopes;
    private readonly AppConfig _config;
    private readonly IMxResolver _mx;
    private readonly ILogger<SystemMail> _logger;
    private readonly OutboundWorkerOptions _options;

    public SystemMail(IServiceScopeFactory scopes, AppConfig config, IMxResolver mx, ILogger<SystemMail> logger)
        : this(scopes, config, mx, logger, new OutboundWorkerOptions())
    {
    }

    internal SystemMail(IServiceScopeFactory scopes, AppConfig config, IMxResolver mx, ILogger<SystemMail> logger, OutboundWorkerOptions options)
    {
        _scopes = scopes;
        _config = config;
        _mx = mx;
        _logger = logger;
        _options = options;
    }

    private string Host => string.IsNullOrWhiteSpace(_config.Server.Hostname) ? "localhost" : _config.Server.Hostname;

    /// <summary>The language of a person, for whoever has the words: the one they chose, else the one of the installation.</summary>
    public CultureInfo CultureOf(string? chosen)
        => CultureInfo.GetCultures(CultureTypes.SpecificCultures).FirstOrDefault(c => c.Name == (string.IsNullOrWhiteSpace(chosen) ? _config.Display.Culture : chosen))
           ?? CultureInfo.InvariantCulture;

    /// <summary>
    /// Sends a message out of the server at once: through the account of the server settings, else – while there is only one tenant – through its
    /// first account that can send, else directly. Returns whether a server took it; nothing is tried again.
    /// </summary>
    public async Task<bool> SendOutAsync(string address, string subject, string text, CancellationToken cancel = default)
    {
        string recipient = MailAddresses.Normalize(address);
        var outcomes = new AttemptOutcomes();
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(MaxDuration);
        try
        {
            using IServiceScope scope = _scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            MailAccount? account = await FindAccountAsync(scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), limit.Token);

            // A provider takes only the address of the account as the sender.
            string sender = account?.Address ?? "postmaster@" + Host;
            var message = new OutboundMessage { MailAccountId = account?.Id, MailAccount = account, EnvelopeFrom = sender, Recipients = [recipient] };   // never saved
            var transport = new OutboundTransport(scope.ServiceProvider.GetRequiredService<ProviderConnector>(), _config, _mx, _options);
            await transport.SendAsync(message, Compose(sender, recipient, subject, text), message.Recipients, outcomes, limit.Token);
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            _logger.LogWarning("A message of MatMail did not leave the server ({Problem}).", ex.GetType().Name);
            return false;
        }

        bool sent = outcomes.All.Any(o => o.State == RecipientState.Delivered);
        if (!sent)
        {
            _logger.LogWarning("No server took a message of MatMail");   // not why: the answer of a server names the address
        }

        return sent;
    }

    /// <summary>Puts a message into the person's own mailbox at home; without one nothing happens.</summary>
    public async Task DeliverAsync(long userId, string subject, string text, CancellationToken cancel = default)
    {
        try
        {
            using IServiceScope scope = _scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            string? address = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().MailboxAliases.IgnoreQueryFilters()
                .Where(a => a.Mailbox!.OwnerUserId == userId && a.Mailbox.Type == MailboxType.Personal && a.Mailbox.IsActive && a.Mailbox.TenantId == a.Mailbox.OwnerUser!.TenantId)
                .Where(a => !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Id)
                .Select(a => a.Address)
                .FirstOrDefaultAsync(cancel);
            if (address is null)
            {
                return;
            }

            using var stream = new MemoryStream();
            await Compose("postmaster@" + Host, address, subject, text).WriteToAsync(stream, cancel);
            await scope.ServiceProvider.GetRequiredService<MailDelivery>().DeliverAsync(stream.ToArray(), new DeliverySource { EnvelopeRecipients = [address] }, cancel);
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            // Told as a courtesy (the mailbox may be full): what it is about has happened all the same.
            _logger.LogWarning(ex, "A message of MatMail could not be put into the mailbox of user {User}.", userId);
        }
    }

    /// <summary>
    /// The name of a person or a tenant inside such a message. They choose it themselves, so it is made harmless: one line without anything a mail
    /// program turns into a link.
    /// </summary>
    public static string Plain(string? name)
    {
        string visible = new((name ?? string.Empty).Select(c => char.IsWhiteSpace(c) ? ' ' : c).Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format).ToArray());
        string plain = visible.Replace("://", " ").Replace("www.", " ", StringComparison.OrdinalIgnoreCase).Replace('@', ' ');
        plain = string.Join(' ', plain.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (plain.Length <= MaxNameLength)
        {
            return plain;
        }

        int end = char.IsHighSurrogate(plain[MaxNameLength - 2]) ? MaxNameLength - 2 : MaxNameLength - 1;
        return plain[..end].TrimEnd() + "…";
    }

    private static async Task<MailAccount?> FindAccountAsync(MatMailDbContext db, CancellationToken cancel)
    {
        IQueryable<MailAccount> accounts = db.MailAccounts.IgnoreQueryFilters().AsNoTracking();
        if (long.TryParse(await SystemSettings.GetAsync(db, SystemSettings.SystemMailAccount, cancel), NumberStyles.None, CultureInfo.InvariantCulture, out long chosen)
            && await accounts.FirstOrDefaultAsync(a => a.Id == chosen, cancel) is { } account)
        {
            return account;   // also when it is switched off, though nothing goes out then: another one would be read by other people than the platform chose
        }

        // The account of a tenant is read by its administrators: automatically only while there is nobody else.
        return await db.Tenants.IgnoreQueryFilters().CountAsync(cancel) != 1
            ? null
            : await accounts.Where(a => a.IsEnabled && a.Role != MailAccountRole.Backup && a.SendHost != null && a.SendHost != "").OrderBy(a => a.Id).FirstOrDefaultAsync(cancel);
    }

    private static MimeMessage Compose(string sender, string recipient, string subject, string text)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("MatMail", sender));
        message.To.Add(MailboxAddress.Parse(recipient));
        message.Subject = subject;
        message.Date = DateTimeOffset.UtcNow;
        message.MessageId = MimeUtils.GenerateMessageId(MailAddresses.DomainOf(sender));
        message.Body = new TextPart("plain") { Text = text };
        return message;
    }
}
