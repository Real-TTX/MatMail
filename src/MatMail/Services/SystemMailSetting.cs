using System.Globalization;
using MatMail.Data;
using MatMail.Versioning;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>An external account messages of MatMail itself can leave through.</summary>
public sealed record SystemMailChoice(long Id, string Address, string Company);

/// <summary>
/// Which external account the messages of MatMail itself leave through (<see cref="SystemMail"/>). The server settings ask for it: whoever administers
/// the tenant of the account can read what is sent there, so it is a decision of the platform.
/// </summary>
public sealed class SystemMailSetting(MatMailDbContext db)
{
    /// <summary>The accounts of all tenants that can send, and always the chosen one: it is used, whatever has become of it, and the page must not say "automatic".</summary>
    public async Task<IReadOnlyList<SystemMailChoice>> ChoicesAsync(CancellationToken cancel = default)
    {
        long? chosen = await StoredAsync(cancel);
        return await db.MailAccounts.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.Id == chosen || (a.IsEnabled && a.Role != MailAccountRole.Backup && a.SendHost != null && a.SendHost != ""))
            .Join(db.Tenants, a => a.TenantId, t => t.Id, (a, t) => new { a.Id, a.Address, Company = t.Name })
            .OrderBy(a => a.Company).ThenBy(a => a.Address)
            .Select(a => new SystemMailChoice(a.Id, a.Address, a.Company))
            .ToListAsync(cancel);
    }

    /// <summary>The chosen account; null: chosen automatically, also when the chosen one was deleted.</summary>
    public async Task<long?> ChosenAsync(CancellationToken cancel = default)
        => await StoredAsync(cancel) is long id && await db.MailAccounts.IgnoreQueryFilters().AnyAsync(a => a.Id == id, cancel) ? id : null;

    public Task SaveAsync(long? accountId) => SystemSettings.SetAsync(db, SystemSettings.SystemMailAccount, accountId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    private async Task<long?> StoredAsync(CancellationToken cancel)
        => long.TryParse(await SystemSettings.GetAsync(db, SystemSettings.SystemMailAccount, cancel), NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;
}
