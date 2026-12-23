using MatMail.Data;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>What a list of the platform asks for: the search text, a tenant, a status filter, the sort and the page (the toolbar of the page).</summary>
public sealed record PlatformListQuery(string? Search, long? TenantId, string? Status, string? Sort, int PageNumber);

/// <summary>A tenant on the start page of the platform with what is in it.</summary>
/// <param name="People">Everybody who works there, the guests too.</param>
public sealed record PlatformTenantRow(long Id, string Name, bool IsActive, int People, int Mailboxes, int Domains, int Accounts, int AccountErrors);

/// <summary>A tenant in the list of all of them.</summary>
/// <param name="Administrators">The names of the active people who hold its built-in role Administrator.</param>
/// <param name="People">Everybody who works there, the guests too.</param>
public sealed record PlatformCompanyRow(
    long Id, string Name, string? Description, bool IsActive, DateTime CreateDate, IReadOnlyList<string> Administrators, int People, int Mailboxes);

/// <summary>A domain in the list across all tenants.</summary>
/// <param name="Waits">A platform administrator still has to say that it belongs to its tenant.</param>
public sealed record PlatformDomainRow(long Id, long TenantId, string Name, string? Notes, bool IsActive, bool Waits, string? CatchAllMailbox, int Addresses);

/// <summary>A mailbox in the list across all tenants.</summary>
public sealed record PlatformMailboxRow(
    long Id, long TenantId, string Name, MailboxType Type, bool IsActive, string? OwnerName, string? PrimaryAddress, int AddressCount, int MessageCount, long UsedBytes, long? QuotaBytes);

/// <summary>The backups of the installation for the start page of the platform: the newest that worked, how many schedules, whether the last run of one failed.</summary>
public sealed record PlatformBackupState(DateTime? LastBackup, int Plans, bool Failed);

/// <summary>An entry of the outgoing queue in the list across all tenants.</summary>
public sealed record PlatformQueueRow(
    long Id, long TenantId, string Subject, string EnvelopeFrom, string[] Recipients, long SizeBytes, OutboundStatus Status, int AttemptCount,
    DateTime NextAttemptDate, DateTime? SentDate, DateTime UpdateDate, string? LastError);

/// <summary>A person in the list across all tenants.</summary>
/// <param name="Companies">The names of all tenants the person works in, their home first.</param>
/// <param name="WithPassword">A password of their own signs them in; not for somebody of a directory, there the directory is asked.</param>
/// <param name="Unconfirmed">Nothing proves that the e-mail address belongs to the person.</param>
public sealed record PlatformUserRow(
    long Id, long TenantId, string AccountName, string DisplayName, IReadOnlyList<string> Companies, bool WithPassword, bool WithIdentity, bool WithDirectory,
    bool Unconfirmed, bool IsActive, bool IsSystemAdmin, DateTime? LastLoginDate, DateTime? LockedUntilDate, bool BlockedByDirectory);

/// <summary>
/// The lists of the platform (<c>Pages/Platform</c>, system administrators only): the tenants with their counts and one list each of the
/// connected accounts, mailboxes, domains and users of <b>all</b> tenants. Every query reads with <c>IgnoreQueryFilters()</c>, which switches the
/// tenant filter off for the whole query (subqueries included) – exactly what these lists are for. Never join such a set with a tenant-filtered
/// one: read the other side in a second query (the counts of <see cref="TenantsAsync"/> are one query per kind for that reason).
/// </summary>
public sealed class PlatformListService(MatMailDbContext db, AccountNames names)
{
    /// <summary>The tenants by name (for the tenant filter and column of the lists).</summary>
    public async Task<IReadOnlyList<Tenant>> ListTenantsAsync(CancellationToken cancel = default)
        => await db.Tenants.IgnoreQueryFilters().AsNoTracking().OrderBy(t => t.Name).ToListAsync(cancel);

    /// <summary>Every tenant with its people, mailboxes, domains, external accounts and accounts in error.</summary>
    public async Task<IReadOnlyList<PlatformTenantRow>> TenantsAsync(CancellationToken cancel = default)
    {
        var tenants = await db.Tenants.IgnoreQueryFilters().AsNoTracking().OrderBy(t => t.Name).Select(t => new { t.Id, t.Name, t.IsActive }).ToListAsync(cancel);
        Dictionary<long, int> atHome = await CountAsync(db.Users.IgnoreQueryFilters().Select(u => u.TenantId), cancel);
        Dictionary<long, int> guests = await CountAsync(db.TenantMemberships.IgnoreQueryFilters().Select(m => m.TenantId), cancel);
        Dictionary<long, int> mailboxes = await CountAsync(db.Mailboxes.IgnoreQueryFilters().Where(m => m.Type != MailboxType.Unassigned).Select(m => m.TenantId), cancel);
        Dictionary<long, int> domains = await CountAsync(db.Domains.IgnoreQueryFilters().Select(d => d.TenantId), cancel);
        Dictionary<long, int> accounts = await CountAsync(db.MailAccounts.IgnoreQueryFilters().Select(a => a.TenantId), cancel);
        Dictionary<long, int> errors = await CountAsync(db.MailAccounts.IgnoreQueryFilters().Where(a => a.IsEnabled && a.LastSyncState == SyncState.Error).Select(a => a.TenantId), cancel);

        static int Of(Dictionary<long, int> counts, long id) => counts.GetValueOrDefault(id);
        return tenants.Select(t => new PlatformTenantRow(
            t.Id, t.Name, t.IsActive, Of(atHome, t.Id) + Of(guests, t.Id), Of(mailboxes, t.Id), Of(domains, t.Id), Of(accounts, t.Id), Of(errors, t.Id))).ToList();
    }

    /// <summary>The tenants as a list. Status: <c>active</c>, <c>inactive</c>; sort: <c>name_desc</c>, <c>created_desc</c>, else by name.</summary>
    public async Task<PageResult<PlatformCompanyRow>> CompaniesAsync(PlatformListQuery list)
    {
        IQueryable<Tenant> query = db.Tenants.IgnoreQueryFilters().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(t => EF.Functions.ILike(t.Name, pattern, "\\") || (t.Description != null && EF.Functions.ILike(t.Description, pattern, "\\")));
        }

        query = list.Status switch
        {
            "active" => query.Where(t => t.IsActive),
            "inactive" => query.Where(t => !t.IsActive),
            _ => query,
        };

        query = list.Sort switch
        {
            "name_desc" => query.OrderByDescending(t => t.Name),
            "created_desc" => query.OrderByDescending(t => t.CreateDate),
            _ => query.OrderBy(t => t.Name),
        };

        PageResult<PlatformCompanyRow> page = await query
            .Select(t => new PlatformCompanyRow(
                t.Id, t.Name, t.Description, t.IsActive, t.CreateDate, Array.Empty<string>(),
                db.Users.Count(u => u.TenantId == t.Id) + db.TenantMemberships.Count(m => m.TenantId == t.Id),
                db.Mailboxes.Count(m => m.TenantId == t.Id && m.Type != MailboxType.Unassigned)))
            .ToPageAsync(list.PageNumber);
        ILookup<long, string> administrators = await AdministratorsOfAsync(page.Rows.Select(r => r.Id).ToArray());
        return page with { Rows = page.Rows.Select(r => r with { Administrators = administrators[r.Id].ToList() }).ToList() };
    }

    private async Task<ILookup<long, string>> AdministratorsOfAsync(long[] tenantIds)
    {
        var holders = await db.UserRoles.IgnoreQueryFilters().AsNoTracking()
            .Where(ur => tenantIds.Contains(ur.Role!.TenantId) && ur.Role.IsBuiltIn && ur.User!.IsActive && ur.User.DirectoryDisabledDate == null)
            .Select(ur => new { ur.Role!.TenantId, ur.Role.Permissions, ur.User!.DisplayName })
            .ToListAsync();
        return holders.Where(h => TwoFactorPolicy.IsAdministrator(false, h.Permissions))
            .OrderBy(h => h.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToLookup(h => h.TenantId, h => h.DisplayName);
    }

    /// <summary>How many domains wait for a platform administrator to say that they belong to their tenant.</summary>
    public Task<int> DomainsToConfirmAsync(CancellationToken cancel = default)
        => db.Domains.IgnoreQueryFilters().CountAsync(d => d.VerifiedDate == null, cancel);

    /// <summary>The connected accounts of all tenants. Status: <c>enabled</c>, <c>disabled</c>, <c>error</c>; sort: <c>name_desc</c>, <c>sync_desc</c>, <c>created_desc</c>, else by name.</summary>
    public async Task<PageResult<MailAccount>> AccountsAsync(PlatformListQuery list, MailAccountRole? role)
    {
        IQueryable<MailAccount> query = db.MailAccounts.IgnoreQueryFilters().AsNoTracking();
        if (list.TenantId is long tenantId)
        {
            query = query.Where(a => a.TenantId == tenantId);
        }

        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(a => EF.Functions.ILike(a.Name, pattern, "\\") || EF.Functions.ILike(a.Address, pattern, "\\")
                                     || (a.ReceiveHost != null && EF.Functions.ILike(a.ReceiveHost, pattern, "\\"))
                                     || (a.SendHost != null && EF.Functions.ILike(a.SendHost, pattern, "\\")));
        }

        if (role is MailAccountRole wanted)
        {
            query = query.Where(a => a.Role == wanted);
        }

        query = list.Status switch
        {
            "enabled" => query.Where(a => a.IsEnabled),
            "disabled" => query.Where(a => !a.IsEnabled),
            "error" => query.Where(a => a.LastSyncState == SyncState.Error),
            _ => query,
        };

        query = list.Sort switch
        {
            "name_desc" => query.OrderByDescending(a => a.Name),
            "sync_desc" => query.OrderByDescending(a => a.LastSyncDate),
            "created_desc" => query.OrderByDescending(a => a.CreateDate),
            _ => query.OrderBy(a => a.Name),
        };

        return await query.ToPageAsync(list.PageNumber);
    }

    /// <summary>The domains of all tenants. Status: <c>active</c>, <c>inactive</c>, <c>waiting</c> (not confirmed); sort: <c>name_desc</c>, <c>addresses_desc</c>, else by name.</summary>
    public async Task<PageResult<PlatformDomainRow>> DomainsAsync(PlatformListQuery list)
    {
        IQueryable<Domain> query = db.Domains.IgnoreQueryFilters().AsNoTracking();
        if (list.TenantId is long tenantId)
        {
            query = query.Where(d => d.TenantId == tenantId);
        }

        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(d => EF.Functions.ILike(d.Name, pattern, "\\") || (d.Notes != null && EF.Functions.ILike(d.Notes, pattern, "\\")));
        }

        query = list.Status switch
        {
            "active" => query.Where(d => d.IsActive),
            "inactive" => query.Where(d => !d.IsActive),
            "waiting" => query.Where(d => d.VerifiedDate == null),
            _ => query,
        };

        query = list.Sort switch
        {
            "name_desc" => query.OrderByDescending(d => d.Name),
            "addresses_desc" => query.OrderByDescending(d => db.MailboxAliases.Count(a => a.Address.EndsWith("@" + d.Name))).ThenBy(d => d.Name),
            _ => query.OrderBy(d => d.Name),
        };

        return await query
            .Select(d => new PlatformDomainRow(
                d.Id, d.TenantId, d.Name, d.Notes, d.IsActive, d.VerifiedDate == null,
                d.CatchAllMailbox != null ? d.CatchAllMailbox.Name : null,
                db.MailboxAliases.Count(a => a.Address.EndsWith("@" + d.Name))))
            .ToPageAsync(list.PageNumber);
    }

    /// <summary>
    /// The mailboxes of all tenants (not the <i>Unassigned</i> buckets). Status: <c>active</c>, <c>inactive</c>, <c>full</c>; sort: <c>name_desc</c>,
    /// <c>size_desc</c>, <c>created_desc</c>, else by name.
    /// </summary>
    public async Task<PageResult<PlatformMailboxRow>> MailboxesAsync(PlatformListQuery list, MailboxType? type)
    {
        IQueryable<Mailbox> query = db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(m => m.Type != MailboxType.Unassigned);
        if (list.TenantId is long tenantId)
        {
            query = query.Where(m => m.TenantId == tenantId);
        }

        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(m => EF.Functions.ILike(m.Name, pattern, "\\")
                                     || db.MailboxAliases.Any(a => a.MailboxId == m.Id && EF.Functions.ILike(a.Address, pattern, "\\"))
                                     || (m.OwnerUser != null && EF.Functions.ILike(m.OwnerUser.DisplayName, pattern, "\\")));
        }

        if (type is MailboxType wanted && wanted != MailboxType.Unassigned)
        {
            query = query.Where(m => m.Type == wanted);
        }

        query = list.Status switch
        {
            "active" => query.Where(m => m.IsActive),
            "inactive" => query.Where(m => !m.IsActive),
            "full" => query.Where(m => m.QuotaBytes != null && db.MailMessages.Where(x => x.MailboxId == m.Id && x.Storage == MessageStorage.Local).Sum(x => x.SizeBytes) >= m.QuotaBytes),
            _ => query,
        };

        query = list.Sort switch
        {
            "name_desc" => query.OrderByDescending(m => m.Name),
            "size_desc" => query.OrderByDescending(m => db.MailMessages.Where(x => x.MailboxId == m.Id && x.Storage == MessageStorage.Local).Sum(x => x.SizeBytes)).ThenBy(m => m.Name),
            "created_desc" => query.OrderByDescending(m => m.CreateDate),
            _ => query.OrderBy(m => m.Name),
        };

        return await query
            .Select(m => new PlatformMailboxRow(
                m.Id,
                m.TenantId,
                m.Name,
                m.Type,
                m.IsActive,
                m.OwnerUser != null ? m.OwnerUser.DisplayName : null,
                db.MailboxAliases.Where(a => a.MailboxId == m.Id && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                    .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).Select(a => a.Address).FirstOrDefault(),
                db.MailboxAliases.Count(a => a.MailboxId == m.Id),
                db.MailMessages.Count(x => x.MailboxId == m.Id),
                db.MailMessages.Where(x => x.MailboxId == m.Id && x.Storage == MessageStorage.Local).Sum(x => x.SizeBytes),
                m.QuotaBytes))
            .ToPageAsync(list.PageNumber);
    }

    /// <summary>
    /// The people of all tenants; one tenant shows its guests, too. Status: <c>active</c>, <c>inactive</c>, <c>locked</c>, <c>admins</c> (platform
    /// administrators), <c>members</c> (of other tenants), <c>identity</c> (connected with MatIdentity), <c>unconfirmed</c> (nothing proves their
    /// e-mail address); sort: <c>name_desc</c>, <c>login_desc</c>, <c>created_desc</c>, else by name.
    /// </summary>
    public async Task<PageResult<PlatformUserRow>> UsersAsync(PlatformListQuery list)
    {
        DateTime now = DateTime.UtcNow;
        IQueryable<MailboxAlias> proven = names.ProvenMailboxAddresses();
        IQueryable<User> query = db.Users.IgnoreQueryFilters().AsNoTracking();
        if (list.TenantId is long tenantId)
        {
            query = query.Where(u => u.TenantId == tenantId || db.TenantMemberships.Any(m => m.UserId == u.Id && m.TenantId == tenantId));
        }

        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\") || (u.Email != null && EF.Functions.ILike(u.Email, pattern, "\\"))
                                     || (u.Username != null && EF.Functions.ILike(u.Username, pattern, "\\"))
                                     || (u.ContactEmail != null && EF.Functions.ILike(u.ContactEmail, pattern, "\\")));
        }

        query = list.Status switch
        {
            "active" => query.Where(u => u.IsActive),
            "inactive" => query.Where(u => !u.IsActive),
            "locked" => query.Where(u => u.LockedUntilDate > now),
            "admins" => query.Where(u => u.IsSystemAdmin),
            "members" => query.Where(u => db.TenantMemberships.Any(m => m.UserId == u.Id)),
            "identity" => query.Where(u => u.ExternalSubject != null),
            "unconfirmed" => query.Where(u => u.Email != null && u.EmailConfirmedDate == null && !proven.Any(a => a.Address == u.Email && a.Mailbox!.OwnerUserId == u.Id)),
            _ => query,
        };

        query = list.Sort switch
        {
            "name_desc" => query.OrderByDescending(u => u.DisplayName),
            "login_desc" => query.OrderByDescending(u => u.LastLoginDate),
            "created_desc" => query.OrderByDescending(u => u.CreateDate),
            _ => query.OrderBy(u => u.DisplayName),
        };

        PageResult<PlatformUserRow> page = await query
            .Select(u => new PlatformUserRow(
                u.Id, u.TenantId, u.Email ?? u.Username ?? string.Empty, u.DisplayName, Array.Empty<string>(),
                u.PasswordHash != "" && u.DirectoryId == null, u.ExternalSubject != null, u.DirectoryId != null,
                u.Email != null && u.EmailConfirmedDate == null && !proven.Any(a => a.Address == u.Email && a.Mailbox!.OwnerUserId == u.Id),
                u.IsActive, u.IsSystemAdmin, u.LastLoginDate, u.LockedUntilDate, u.DirectoryDisabledDate != null))
            .ToPageAsync(list.PageNumber);
        ILookup<long, string> companies = await CompaniesOfAsync(page.Rows.Select(r => r.Id).ToArray());
        return page with { Rows = page.Rows.Select(r => r with { Companies = companies[r.Id].ToList() }).ToList() };
    }

    /// <summary>The names of the tenants these people work in, the home of each first.</summary>
    private async Task<ILookup<long, string>> CompaniesOfAsync(long[] userIds)
    {
        var homes = await db.Users.IgnoreQueryFilters().Where(u => userIds.Contains(u.Id))
            .Join(db.Tenants, u => u.TenantId, t => t.Id, (u, t) => new { u.Id, t.Name, IsGuest = false }).ToListAsync();
        var others = await db.TenantMemberships.IgnoreQueryFilters().Where(m => userIds.Contains(m.UserId))
            .Join(db.Tenants, m => m.TenantId, t => t.Id, (m, t) => new { Id = m.UserId, t.Name, IsGuest = true }).ToListAsync();
        return homes.Concat(others).OrderBy(c => c.IsGuest).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToLookup(c => c.Id, c => c.Name);
    }

    /// <summary>The backups of the installation (plans and runs belong to no tenant).</summary>
    public async Task<PlatformBackupState> BackupStateAsync(CancellationToken cancel = default)
        => new(
            await db.BackupRuns.AsNoTracking().Where(r => r.Status == BackupRunStatus.Succeeded).MaxAsync(r => (DateTime?)r.StartedDate, cancel),
            await db.BackupPlans.CountAsync(p => p.IsActive, cancel),
            await db.BackupPlans.AnyAsync(p => p.IsActive && p.LastStatus == BackupRunStatus.Failed, cancel));

    /// <summary>The outgoing queue of all tenants. Status: an <see cref="OutboundStatus"/> or <c>All</c>, else what has not left yet; sort: <c>created_asc</c>, <c>next_asc</c>, else the newest first.</summary>
    public async Task<PageResult<PlatformQueueRow>> QueueAsync(PlatformListQuery list)
    {
        IQueryable<OutboundMessage> query = db.OutboundMessages.IgnoreQueryFilters().AsNoTracking();
        if (list.TenantId is long tenantId)
        {
            query = query.Where(o => o.TenantId == tenantId);
        }

        if (!string.IsNullOrWhiteSpace(list.Search))
        {
            string pattern = Pager.ContainsPattern(list.Search);
            query = query.Where(o => EF.Functions.ILike(o.Subject, pattern, "\\") || EF.Functions.ILike(o.EnvelopeFrom, pattern, "\\")
                                     || (o.LastError != null && EF.Functions.ILike(o.LastError, pattern, "\\"))
                                     || o.Recipients.Any(r => EF.Functions.ILike(r, pattern, "\\")));
        }

        if (Enum.TryParse(list.Status, out OutboundStatus status))
        {
            query = query.Where(o => o.Status == status);
        }
        else if (string.IsNullOrEmpty(list.Status))
        {
            query = query.NotSentYet();   // like the page of a tenant
        }

        query = list.Sort switch
        {
            "created_asc" => query.OrderBy(o => o.CreateDate),
            "next_asc" => query.OrderBy(o => o.NextAttemptDate),
            _ => query.OrderByDescending(o => o.CreateDate),
        };

        return await query
            .Select(o => new PlatformQueueRow(o.Id, o.TenantId, o.Subject, o.EnvelopeFrom, o.Recipients, o.SizeBytes, o.Status, o.AttemptCount, o.NextAttemptDate, o.SentDate, o.UpdateDate, o.LastError))
            .ToPageAsync(list.PageNumber);
    }

    private static async Task<Dictionary<long, int>> CountAsync(IQueryable<long> tenantIds, CancellationToken cancel)
        => await tenantIds.GroupBy(id => id).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.Count, cancel);
}
