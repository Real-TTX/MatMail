using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>What the address page edits.</summary>
/// <param name="RegisterDomain">Registers the domain of the address for the tenant when nobody has it yet; only for somebody who may do that.</param>
public sealed record AddressInput(string Address, bool IsPrimary, bool CanSend = true, long? SendAccountId = null, bool RegisterDomain = false);

/// <summary>What changed with the owner of a mailbox, to be told once it is saved (<see cref="MailboxService.TellAsync(OwnerChange)"/>).</summary>
internal sealed record OwnerChange(long? Before, long? After, StoppedForwarding Forwarding);

/// <summary>How many forwarding rules of a mailbox were switched off.</summary>
internal sealed record StoppedForwarding(long TenantId, string Mailbox, int Rules);

/// <summary>
/// Creating and shaping mailboxes: the default folders, addresses (aliases), the owner, the tenant's "Unassigned" bucket and who
/// may work in a mailbox. Message handling lives in <see cref="MailStore"/>. The address of an own mailbox signs its owner in, so whatever gives a
/// mailbox an address or an owner asks <see cref="AccountNames"/> under its lock.
/// </summary>
public sealed class MailboxService
{
    public const string NoMailbox = "The mailbox does not exist.";
    public const string NameMissing = "Name is required.";
    public const string AddressTaken = "This address is already in use.";
    public const string NoDomainYet = "Add a domain first.";
    public const string NotOurDomain = "The mailbox needs an address of your company.";
    public const string ForeignDomain = "This domain belongs to another company.";
    public const string HasMailbox = "This person already has a mailbox of their own.";
    public const string NotInCompany = "The person does not belong to this company.";

    /// <summary>The folders every mailbox starts with. Names are IMAP-style; the web client shows localized labels by kind.</summary>
    public static readonly IReadOnlyList<(string Name, FolderKind Kind)> DefaultFolders = new[]
    {
        ("INBOX", FolderKind.Inbox),
        ("Drafts", FolderKind.Drafts),
        ("Sent", FolderKind.Sent),
        ("Junk", FolderKind.Junk),
        ("Trash", FolderKind.Trash),
        ("Archive", FolderKind.Archive),
    };

    private readonly MatMailDbContext _db;
    private readonly CurrentUser _current;
    private readonly AccountNames _names;
    private readonly SessionCache _cache;
    private readonly ActivityLogger _log;

    public MailboxService(MatMailDbContext db, CurrentUser current, AccountNames names, SessionCache cache, ActivityLogger log)
    {
        _db = db;
        _current = current;
        _names = names;
        _cache = cache;
        _log = log;
    }

    /// <summary>Creates a mailbox with its default folders (and optionally its primary address). Saves.</summary>
    public async Task<Mailbox> CreateMailboxAsync(string name, MailboxType type, long? ownerUserId, long? tenantId = null)
    {
        long tenant = tenantId ?? _current.TenantId ?? throw new InvalidOperationException("No tenant to create the mailbox in.");

        if (ownerUserId is long owner && !await BelongsToTenantAsync(owner, tenant))
        {
            throw new InvalidOperationException("The owner of a mailbox has to belong to its tenant.");
        }

        var mailbox = new Mailbox { TenantId = tenant, Name = name.Trim(), Type = type, OwnerUserId = ownerUserId };
        _db.Mailboxes.Add(mailbox);
        await _db.SaveChangesAsync();

        await EnsureDefaultFoldersAsync(mailbox);
        return mailbox;
    }

    /// <summary>Somebody belongs to a tenant when it is their home or they are a member of it (docs/concept-tenant-memberships.md).</summary>
    private async Task<bool> BelongsToTenantAsync(long userId, long tenantId, CancellationToken cancel = default)
        => await _db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == userId && u.TenantId == tenantId, cancel)
           || await _db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.UserId == userId && m.TenantId == tenantId, cancel);

    /// <summary>Whether the person owns a personal mailbox in the tenant already: everybody has one at most.</summary>
    private Task<bool> OwnsMailboxAsync(long userId, long tenantId, CancellationToken cancel)
        => _db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenantId && m.Type == MailboxType.Personal && m.OwnerUserId == userId, cancel);

    /// <summary>Why somebody cannot own a personal mailbox in the tenant (a key), or null.</summary>
    public async Task<string?> CheckOwnerAsync(long userId, long tenantId, CancellationToken cancel = default)
        => !await BelongsToTenantAsync(userId, tenantId, cancel) ? NotInCompany : await OwnsMailboxAsync(userId, tenantId, cancel) ? HasMailbox : null;

    /// <summary>A shared mailbox with its first address. Both are checked before anything is saved. Returns its id or what is wrong (a key).</summary>
    public Task<(long? Id, string? Error)> CreateSharedAsync(string name, string address, CancellationToken cancel = default)
        => CreateAsync(name, MailboxType.Shared, null, address, cancel);

    /// <summary>The personal mailbox of somebody of the open tenant who has none yet, with or without an address. Returns its id or what is wrong (a key).</summary>
    public Task<(long? Id, string? Error)> CreatePersonalAsync(string name, long ownerUserId, string? address, CancellationToken cancel = default)
        => CreateAsync(name, MailboxType.Personal, ownerUserId, address, cancel);

    private async Task<(long? Id, string? Error)> CreateAsync(string name, MailboxType type, long? ownerUserId, string? address, CancellationToken cancel)
    {
        long tenant = _current.TenantId ?? throw new InvalidOperationException("No tenant to create the mailbox in");
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        string? error = string.IsNullOrWhiteSpace(name) ? NameMissing : ownerUserId is long owner ? await CheckOwnerAsync(owner, tenant, cancel) : null;
        error ??= address is null ? null : await CheckAddressAsync(address, tenant, ownerUserId, cancel: cancel);
        if (error is not null)
        {
            return (null, error);
        }

        Mailbox mailbox = await CreateMailboxAsync(name, type, ownerUserId, tenant);
        error = address is null ? null : await AddAddressAsync(mailbox, address, isPrimary: true);
        if (error is not null)
        {
            return (null, error);
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        InvalidateOwner(ownerUserId);
        return (mailbox.Id, null);
    }

    /// <summary>Adds the folders a mailbox is missing. Saves.</summary>
    public async Task EnsureDefaultFoldersAsync(Mailbox mailbox)
    {
        HashSet<FolderKind> existing = (await _db.MailFolders
                .Where(f => f.MailboxId == mailbox.Id && f.Kind != FolderKind.Custom)
                .Select(f => f.Kind)
                .ToListAsync())
            .ToHashSet();

        long validity = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach ((string folderName, FolderKind kind) in DefaultFolders)
        {
            if (existing.Contains(kind))
            {
                continue;
            }

            _db.MailFolders.Add(new MailFolder
            {
                TenantId = mailbox.TenantId,
                MailboxId = mailbox.Id,
                Name = folderName,
                Kind = kind,
                UidValidity = validity++,
                UidNext = 1,
            });
        }

        await _db.SaveChangesAsync();
    }

    /// <summary>The tenant's "Unassigned" mailbox (created on demand): where mail nobody could be found for ends up.</summary>
    public async Task<Mailbox> GetUnassignedMailboxAsync(long tenantId)
    {
        Mailbox? mailbox = await _db.Mailboxes.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.TenantId == tenantId && m.Type == MailboxType.Unassigned);
        if (mailbox is not null)
        {
            return mailbox;
        }

        return await CreateMailboxAsync("Unassigned", MailboxType.Unassigned, null, tenantId);
    }

    // ---- addresses -------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether a mailbox of the tenant may have this address: its domain belongs to the tenant, no other mailbox has it and nobody but the owner signs
    /// in with it. Returns what is wrong (a key) or null. Asked under the lock of <see cref="AccountNames"/>.
    /// </summary>
    /// <param name="ownerUserId">The owner of the personal mailbox; null: a shared one or one without an owner.</param>
    /// <param name="registerDomain">The domain is registered with the address when nobody has it yet.</param>
    /// <param name="addressId">The address that is changed to this one.</param>
    internal async Task<string?> CheckAddressAsync(
        string address, long tenantId, long? ownerUserId, bool registerDomain = false, long? addressId = null, CancellationToken cancel = default)
    {
        string normalized = MailAddresses.Normalize(address);
        if (!MailAddresses.TrySplit(normalized, out _, out string domain))
        {
            return AccountNames.EmailInvalid;
        }

        long? domainOf = await _db.Domains.IgnoreQueryFilters().Where(d => d.Name == domain).Select(d => (long?)d.TenantId).FirstOrDefaultAsync(cancel);
        if (domainOf is null && !registerDomain)
        {
            return await _db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId, cancel) ? NotOurDomain : NoDomainYet;
        }

        if (domainOf is not null && domainOf != tenantId)
        {
            return ForeignDomain;
        }

        if (await _db.MailboxAliases.IgnoreQueryFilters().AnyAsync(a => a.Address == normalized && a.Id != addressId, cancel))
        {
            return AddressTaken;
        }

        return await _names.CheckMailboxAddressAsync(normalized, ownerUserId, cancel);
    }

    /// <summary>
    /// Adds an address to a mailbox. Returns an error text (English source string) or null on success.
    /// The domain must be registered for the tenant; with <paramref name="registerDomain"/> it is registered on the fly.
    /// </summary>
    public async Task<string?> AddAddressAsync(Mailbox mailbox, string address, bool isPrimary, bool canSend = true, long? sendAccountId = null, bool registerDomain = false)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync();
        long? owner = await OwnerNowAsync(mailbox.Id);
        string? error = await CheckAddressAsync(address, mailbox.TenantId, owner, registerDomain);
        if (error is not null)
        {
            return error;
        }

        var alias = new MailboxAlias { TenantId = mailbox.TenantId, MailboxId = mailbox.Id };
        _db.MailboxAliases.Add(alias);
        await FillAsync(alias, new AddressInput(address, isPrimary, canSend, sendAccountId, registerDomain));
        return await SaveAddressAsync(own, owner);
    }

    /// <summary>Changes an address of a mailbox of the open tenant. Only a different address is checked. Returns what is wrong (a key) or null.</summary>
    public async Task<string?> ChangeAddressAsync(long mailboxId, long addressId, AddressInput input)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync();
        MailboxAlias? alias = await _db.MailboxAliases.Include(a => a.Mailbox).FirstOrDefaultAsync(a => a.Id == addressId && a.MailboxId == mailboxId);
        if (alias?.Mailbox is not { } mailbox)
        {
            return NoMailbox;
        }

        long? owner = await OwnerNowAsync(mailboxId);
        string? error = MailAddresses.Normalize(input.Address) == alias.Address
            ? null
            : await CheckAddressAsync(input.Address, mailbox.TenantId, owner, input.RegisterDomain, addressId);
        if (error is not null)
        {
            return error;
        }

        await FillAsync(alias, input);
        return await SaveAddressAsync(own, owner);
    }

    /// <summary>The owner under the lock: a page has read the mailbox before it, and somebody else may have given it away since.</summary>
    private Task<long?> OwnerNowAsync(long mailboxId)
        => _db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailboxId).Select(m => m.OwnerUserId).FirstOrDefaultAsync();

    /// <summary>Takes an address away from a mailbox of the open tenant. Returns whether it was there.</summary>
    public async Task<bool> DeleteAddressAsync(long mailboxId, long addressId)
    {
        long? owner = await _db.Mailboxes.Where(m => m.Id == mailboxId).Select(m => m.OwnerUserId).FirstOrDefaultAsync();
        int deleted = await _db.MailboxAliases.Where(a => a.Id == addressId && a.MailboxId == mailboxId).ExecuteDeleteAsync();
        InvalidateOwner(owner);
        return deleted > 0;
    }

    private async Task FillAsync(MailboxAlias alias, AddressInput input)
    {
        string address = MailAddresses.Normalize(input.Address);
        string domain = MailAddresses.DomainOf(address);
        bool isCatchAll = MailAddresses.IsCatchAll(address);
        if (input.RegisterDomain && !await _db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == domain))
        {
            _db.Domains.Add(DomainService.New(alias.TenantId, domain, await DomainService.ConfirmsAtOnceAsync(_db, _current)));
        }

        alias.Address = address;
        alias.IsPrimary = input.IsPrimary && !isCatchAll;
        alias.CanSend = input.CanSend && !isCatchAll;
        alias.SendAccountId = input.SendAccountId;
        if (alias.IsPrimary)
        {
            List<MailboxAlias> others = await _db.MailboxAliases.Where(a => a.MailboxId == alias.MailboxId && a.Id != alias.Id && a.IsPrimary).ToListAsync();
            others.ForEach(a => a.IsPrimary = false);
        }
    }

    private async Task<string?> SaveAddressAsync(IDbContextTransaction? own, long? ownerUserId)
    {
        string? error = await _names.SaveAsync();
        if (error is not null)
        {
            return error;
        }

        if (own is not null)
        {
            await own.CommitAsync();
        }

        InvalidateOwner(ownerUserId);
        return null;
    }

    /// <summary>The addresses of an own mailbox are names of the person: what the session knows of them is read again.</summary>
    private void InvalidateOwner(long? ownerUserId)
    {
        if (ownerUserId is long owner)
        {
            _cache.InvalidateUser(owner);
        }
    }

    // ---- the owner -------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives a personal mailbox of the open tenant to somebody else of the tenant, or takes the owner away. The messages stay; forwarding rules are
    /// switched off. Refused while somebody else signs in with one of its addresses. Returns what is wrong (a key) or null.
    /// </summary>
    public async Task<string?> SetOwnerAsync(long mailboxId, long? userId, CancellationToken cancel = default)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        (OwnerChange? change, string? error) = await HandOverAsync(mailboxId, userId, cancel);
        if (error is not null)
        {
            return error;
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        if (change is not null)
        {
            await TellAsync(change);
        }

        return null;
    }

    /// <summary>The change of the owner inside a transaction that holds the lock; whoever commits it calls <see cref="TellAsync(OwnerChange)"/> afterwards. No change: neither.</summary>
    internal async Task<(OwnerChange? Change, string? Error)> HandOverAsync(long mailboxId, long? userId, CancellationToken cancel = default)
    {
        Mailbox? mailbox = await _db.Mailboxes.FirstOrDefaultAsync(m => m.Id == mailboxId && m.Type == MailboxType.Personal, cancel);
        if (mailbox is null)
        {
            return (null, NoMailbox);
        }

        await _db.Entry(mailbox).ReloadAsync(cancel);   // the page may have read it before the lock
        long? before = mailbox.OwnerUserId;
        if (before == userId)
        {
            return (null, null);
        }

        string? error = userId is long next ? await CheckOwnerAsync(next, mailbox.TenantId, cancel) : null;
        foreach (string address in error is null ? await GetAddressesAsync(mailboxId, cancel) : [])
        {
            error ??= await _names.CheckMailboxAddressAsync(address, userId, cancel);
        }

        if (error is not null)
        {
            return (null, error);
        }

        mailbox.OwnerUserId = userId;
        await _db.SaveChangesAsync(cancel);
        int rules = await StopForwardingAsync(_db, [mailboxId], null, cancel);
        return (new OwnerChange(before, userId, new StoppedForwarding(mailbox.TenantId, mailbox.Name, rules)), null);
    }

    internal async Task TellAsync(OwnerChange change)
    {
        InvalidateOwner(change.Before);
        InvalidateOwner(change.After);
        await TellAsync(change.Forwarding);
    }

    internal async Task TellAsync(StoppedForwarding stopped)
    {
        if (stopped.Rules > 0)
        {
            await _log.InfoAsync(
                ActivityCategory.Admin, $"Forwarding was switched off in {stopped.Rules} rule(s) of the mailbox '{stopped.Mailbox}'.",
                tenantId: stopped.TenantId, userId: _current.UserId);
        }
    }

    /// <summary>
    /// Switches off the rules that forward mail. Rules run whoever made them, so mail would go on to a private address after somebody has left. Called
    /// in the transaction that changes who a mailbox belongs to.
    /// </summary>
    /// <param name="madeBy">Only the rules this person made, or let forward (saving a rule writes its actions anew); null: all of them (the mailbox changes or loses its owner).</param>
    /// <returns>How many rules were switched off.</returns>
    internal static Task<int> StopForwardingAsync(MatMailDbContext db, IReadOnlyCollection<long> mailboxIds, long? madeBy, CancellationToken cancel = default)
        => db.MailRules.IgnoreQueryFilters()
            .Where(r => mailboxIds.Contains(r.MailboxId) && r.IsActive)
            .Where(r => r.Actions.Any(a => a.Type == RuleActionType.ForwardTo && (madeBy == null || r.CreateUserId == madeBy || a.CreateUserId == madeBy)))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.IsActive, false).SetProperty(r => r.UpdateDate, DateTime.UtcNow), cancel);

    /// <summary>
    /// What goes on forwarding after somebody is gone for good: every rule of the mailboxes they own (they stay without an owner), and the rules they
    /// made in other mailboxes, in every tenant and whether they still have access or not. Called before the person is deleted.
    /// </summary>
    /// <param name="tenantId">Only in this tenant, which they leave; null: everywhere.</param>
    internal async Task<IReadOnlyList<StoppedForwarding>> StopForwardingOfAsync(long userId, long? tenantId = null, CancellationToken cancel = default)
    {
        var mailboxes = await _db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => tenantId == null || m.TenantId == tenantId)
            .Where(m => m.OwnerUserId == userId || _db.MailRules.Any(r => r.MailboxId == m.Id && (r.CreateUserId == userId || r.Actions.Any(a => a.CreateUserId == userId))))
            .Select(m => new { m.Id, m.TenantId, m.Name, IsOwn = m.OwnerUserId == userId })
            .ToListAsync(cancel);
        var stopped = new List<StoppedForwarding>();
        foreach (var mailbox in mailboxes)
        {
            int rules = await StopForwardingAsync(_db, [mailbox.Id], mailbox.IsOwn ? null : userId, cancel);
            stopped.Add(new StoppedForwarding(mailbox.TenantId, mailbox.Name, rules));
        }

        return stopped;
    }

    // ---- reading ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>The addresses of a mailbox, the primary one first.</summary>
    public Task<List<string>> GetAddressesAsync(long mailboxId, CancellationToken cancel = default)
        => _db.MailboxAliases.AsNoTracking().Where(a => a.MailboxId == mailboxId)
            .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).Select(a => a.Address).ToListAsync(cancel);

    /// <summary>The address each of these mailboxes is known by: the primary one, never a catch-all. A mailbox without one is not in the answer.</summary>
    public async Task<Dictionary<long, string>> GetMainAddressesAsync(IReadOnlyCollection<long> mailboxIds, CancellationToken cancel = default)
        => (await _db.MailboxAliases.AsNoTracking().Where(a => mailboxIds.Contains(a.MailboxId) && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address)
                .Select(a => new { a.MailboxId, a.Address }).ToListAsync(cancel))
            .GroupBy(a => a.MailboxId).ToDictionary(g => g.Key, g => g.First().Address);

    /// <summary>The display name of the person who owns a personal mailbox (of any tenant), or null.</summary>
    public Task<string?> GetOwnerNameAsync(long ownerUserId, CancellationToken cancel = default)
        => _db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == ownerUserId).Select(u => u.DisplayName).FirstOrDefaultAsync(cancel);
}
