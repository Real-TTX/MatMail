using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>What the domain form edits. The name counts for a new domain only.</summary>
public sealed class DomainInput
{
    public string? Name { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>The mailbox for unknown addresses; null = the tenant's "Unassigned" mailbox.</summary>
    public long? CatchAllMailboxId { get; set; }
    public string? Notes { get; set; }
}

/// <summary>
/// The only writer of <see cref="Domain"/>. A domain is confirmed at once when a platform administrator (or the system) registers it or while there
/// is only one tenant; every other one waits until a platform administrator says that it belongs to the tenant (<see cref="Domain.VerifiedDate"/>).
/// Its name never changes: a harmless name that was confirmed could become the domain of a big provider. Domains decide who may have which
/// address, so they are written under the lock of <see cref="AccountNames"/>.
/// </summary>
public sealed class DomainService(MatMailDbContext db, AccountNames names, CurrentUser current, SessionCache cache, ActivityLogger log)
{
    public const string NameInvalid = "This is not a valid domain name.";
    public const string NameTaken = "This domain is already registered.";

    private const string NoDomain = "The domain does not exist.";
    private const string HasAddresses = "Remove the addresses of this domain first.";

    /// <summary>A row for a new domain. Whether it is confirmed: <see cref="ConfirmsAtOnceAsync"/>.</summary>
    internal static Domain New(long tenantId, string name, bool confirmed)
        => new() { TenantId = tenantId, Name = name, VerifiedDate = confirmed ? DateTime.UtcNow : null };

    /// <summary>Whether nobody has to confirm a domain that is registered now: the platform does it, or there is nobody else to take it away from.</summary>
    internal static async Task<bool> ConfirmsAtOnceAsync(MatMailDbContext db, CurrentUser current, CancellationToken cancel = default)
        => current.IsSystemAdmin || await db.Tenants.IgnoreQueryFilters().CountAsync(cancel) == 1;

    /// <summary>Registers a domain for the open tenant or saves one of it. Returns its id or what is wrong (a key).</summary>
    public async Task<(long? Id, string? Error)> SaveAsync(long? id, DomainInput input, CancellationToken cancel = default)
    {
        long tenant = current.TenantId ?? throw new InvalidOperationException("No tenant to register the domain in");
        await using IDbContextTransaction? own = await names.BeginAsync(cancel);

        Domain? domain = id is long known ? await db.Domains.FirstOrDefaultAsync(d => d.Id == known && d.TenantId == tenant, cancel) : null;
        if (id is not null && domain is null)
        {
            return (null, NoDomain);
        }

        if (domain is null)
        {
            string name = MailAddresses.Normalize(input.Name ?? string.Empty);
            string? error = !MailAddresses.IsValidDomain(name) ? NameInvalid
                : await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == name, cancel) ? NameTaken
                : null;
            if (error is not null)
            {
                return (null, error);
            }

            domain = New(tenant, name, await ConfirmsAtOnceAsync(db, current, cancel));
        }

        if (input.CatchAllMailboxId is long mailboxId
            && !await db.Mailboxes.AnyAsync(m => m.Id == mailboxId && m.TenantId == tenant && m.Type != MailboxType.Unassigned, cancel))
        {
            return (null, MailboxService.NoMailbox);
        }

        domain.IsActive = input.IsActive;
        domain.CatchAllMailboxId = input.CatchAllMailboxId;
        domain.Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();
        if (id is null)
        {
            db.Domains.Add(domain);
        }

        await db.SaveChangesAsync(cancel);
        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        return (domain.Id, null);
    }

    /// <summary>
    /// Lets go of a domain of the open tenant that has no addresses any more. Whoever registers it again starts from nothing: not confirmed, it takes
    /// in nobody, and the people here who have an address of it sign in with it but prove nothing by it.
    /// </summary>
    public async Task<string?> DeleteAsync(long id, CancellationToken cancel = default)
    {
        await using IDbContextTransaction? own = await names.BeginAsync(cancel);
        Domain? domain = await db.Domains.FirstOrDefaultAsync(d => d.Id == id, cancel);
        if (domain is null)
        {
            return NoDomain;
        }

        if (await db.MailboxAliases.IgnoreQueryFilters().AnyAsync(a => a.TenantId == domain.TenantId && a.Address.EndsWith("@" + domain.Name), cancel))
        {
            return HasAddresses;
        }

        db.Domains.Remove(domain);
        await db.SaveChangesAsync(cancel);
        if (domain.VerifiedDate is not null)
        {
            // Another tenant may get the domain: a right or an invitation for one of its addresses must not reach somebody who had it here.
            await db.Users.IgnoreQueryFilters()
                .Where(u => u.TenantId == domain.TenantId && u.EmailConfirmedDate != null && u.Email!.EndsWith("@" + domain.Name))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmedDate, (DateTime?)null).SetProperty(u => u.UpdateDate, DateTime.UtcNow), cancel);
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        cache.Clear();
        return null;
    }

    /// <summary>
    /// These domains, of any tenant, take in new people of MatIdentity by themselves, and no others. That confirms them too. The caller
    /// (<see cref="NewPeopleService.SaveAsync"/>) has checked who asks and holds the lock and the transaction.
    /// </summary>
    internal async Task ReleaseAsync(IReadOnlyCollection<long> ids, CancellationToken cancel = default)
    {
        // In SQL, as below: they are domains of other tenants. A domain that is switched off, or whose tenant is, is not on the page and stays as it is.
        DateTime now = DateTime.UtcNow;
        IQueryable<Domain> shown = db.Domains.IgnoreQueryFilters().Where(d => d.IsActive && db.Tenants.Any(t => t.Id == d.TenantId && t.IsActive));
        await shown.Where(d => d.TakesNewPeople && !ids.Contains(d.Id)).ExecuteUpdateAsync(
            s => s.SetProperty(d => d.TakesNewPeople, false).SetProperty(d => d.UpdateDate, now).SetProperty(d => d.UpdateUserId, current.UserId), cancel);
        await shown.Where(d => !d.TakesNewPeople && ids.Contains(d.Id)).ExecuteUpdateAsync(
            s => s.SetProperty(d => d.TakesNewPeople, true).SetProperty(d => d.VerifiedDate, d => d.VerifiedDate ?? now).SetProperty(d => d.UpdateDate, now)
                .SetProperty(d => d.UpdateUserId, current.UserId), cancel);
    }

    /// <summary>A platform administrator says that a domain (of any tenant) belongs to its tenant: from now on its addresses prove who somebody is.</summary>
    public async Task<string?> ConfirmAsync(long id, CancellationToken cancel = default)
    {
        if (!current.IsSystemAdmin)
        {
            return UserService.OnlyPlatform;
        }

        Domain? domain;
        await using (IDbContextTransaction? own = await names.BeginAsync(cancel))
        {
            domain = await db.Domains.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancel);
            if (domain is null)
            {
                return NoDomain;
            }

            if (domain.VerifiedDate is not null)
            {
                return null;
            }

            // In SQL: the domain is one of another tenant than the platform administrator has open, whose rows the context refuses to write.
            DateTime now = DateTime.UtcNow;
            await db.Domains.IgnoreQueryFilters().Where(d => d.Id == id).ExecuteUpdateAsync(
                s => s.SetProperty(d => d.VerifiedDate, (DateTime?)now).SetProperty(d => d.UpdateDate, now).SetProperty(d => d.UpdateUserId, current.UserId), cancel);
            if (own is not null)
            {
                await own.CommitAsync(cancel);
            }
        }

        cache.Clear();
        await log.InfoAsync(ActivityCategory.Admin, $"The domain '{domain.Name}' was confirmed.", tenantId: domain.TenantId, userId: current.UserId);
        return null;
    }
}
