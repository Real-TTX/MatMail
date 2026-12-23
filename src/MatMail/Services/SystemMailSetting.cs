using System.Globalization;
using MatMail.Data;
using MatMail.Versioning;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>An external account messages of MatMail itself can leave through.</summary>
/// <param name="IsOn">It is switched on.</param>
/// <param name="HasServer">It has a server to send through.</param>
public sealed record SystemMailChoice(long Id, string Address, string Company, bool IsOn, bool HasServer)
{
    /// <summary>What is given to the account goes out; else it stays here (<see cref="MailServer.Outbound.OutboundTransport"/>).</summary>
    public bool Sends => IsOn && HasServer;
}

/// <summary>
/// Which external account the messages of MatMail itself leave through (<see cref="SystemMail"/>). The server settings ask for it: whoever administers
/// the tenant of the account can read what is sent there, so it is a decision of the platform.
/// </summary>
public sealed class SystemMailSetting(MatMailDbContext db)
{
    /// <summary>
    /// The accounts of all tenants that can send, and always the chosen one: no other one is used in its place, so the page must not say "automatic". When it
    /// cannot send any more nothing goes out (<see cref="SystemMailChoice.Sends"/>), and the page says that.
    /// </summary>
    public async Task<IReadOnlyList<SystemMailChoice>> ChoicesAsync(CancellationToken cancel = default)
    {
        long? chosen = await StoredAsync(cancel);
        return await db.MailAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.Id == chosen || (a.IsEnabled && a.Role != MailAccountRole.Backup && a.SendHost != null && a.SendHost != ""))
            .Join(db.Tenants, a => a.TenantId, t => t.Id, (a, t) => new { a.Id, a.Address, Company = t.Name, a.IsEnabled, HasServer = a.SendHost != null && a.SendHost != "" })
            .OrderBy(a => a.Company).ThenBy(a => a.Address)
            .Select(a => new SystemMailChoice(a.Id, a.Address, a.Company, a.IsEnabled, a.HasServer))
            .ToListAsync(cancel);
    }

    /// <summary>"Automatic" finds an account only while there is one tenant: the account of a tenant is read by its administrators.</summary>
    public async Task<bool> AutomaticFindsNoneAsync(CancellationToken cancel = default) => await db.Tenants.IgnoreQueryFilters().CountAsync(cancel) != 1;

    /// <summary>The chosen account; null: chosen automatically, also when the chosen one was deleted.</summary>
    public async Task<long?> ChosenAsync(CancellationToken cancel = default)
        => await StoredAsync(cancel) is long id && await db.MailAccounts.IgnoreQueryFilters().AnyAsync(a => a.Id == id, cancel) ? id : null;

    public Task SaveAsync(long? accountId) => SystemSettings.SetAsync(db, SystemSettings.SystemMailAccount, accountId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    private async Task<long?> StoredAsync(CancellationToken cancel)
        => long.TryParse(await SystemSettings.GetAsync(db, SystemSettings.SystemMailAccount, cancel), NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;
}
