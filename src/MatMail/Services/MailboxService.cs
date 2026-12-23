using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>What the address page edits.</summary>
/// <param name="RegisterDomain">Registers the domain of the address for the tenant when nobody has it yet; only for somebody who may do that.</param>
public sealed record AddressInput(string Address, bool IsPrimary, bool CanSend = true, long? SendAccountId = null, bool RegisterDomain = false);

/// <summary>What the page of a mailbox edits, apart from its owner and its addresses.</summary>
/// <param name="QuotaBytes">Null: no limit.</param>
public sealed record MailboxInput(string Name, string? Description, bool IsActive, long? QuotaBytes);

/// <summary>What the list of mailboxes is asked for.</summary>
/// <param name="People">Whose mailboxes fit the search too: the ones they own and the ones they were given (<see cref="MailboxAccessService.FindPeopleAsync"/>).</param>
/// <param name="Status">active | inactive; anything else: both.</param>
/// <param name="Sort">name_desc | messages_desc | size_desc | created_desc; anything else: by name. "Unassigned" always comes last.</param>
public sealed record MailboxQuery(
    string? Search = null, IReadOnlyCollection<long>? People = null, MailboxType? Type = null, string? Status = null, string? Sort = null, int Page = 1,
    int PageSize = Pager.DefaultPageSize);

/// <summary>A mailbox in the list of mailboxes. Who can open it is asked for the whole page at once (<see cref="MailboxAccessService"/>).</summary>
/// <param name="Address">The primary one, else the first, or null. Never a catch-all: nobody writes to it.</param>
public sealed record MailboxRow(
    long Id, string Name, MailboxType Type, bool IsActive, bool HasOwner, string? Address, int AddressCount, int Messages, long UsedBytes, long? QuotaBytes);

/// <summary>An address of a mailbox, for its pages.</summary>
/// <param name="SendAccount">The name of the external account that sends for it, or null.</param>
public sealed record AddressRow(long Id, string Address, bool IsPrimary, bool IsCatchAll, bool CanSend, long? SendAccountId, string? SendAccount);

/// <summary>What changed with the owner of a mailbox, to be told once it is saved (<see cref="MailboxService.TellAsync(OwnerChange)"/>).</summary>
internal sealed record OwnerChange(long? Before, long? After, StoppedForwarding Forwarding);

/// <summary>How many forwarding rules of a mailbox were switched off.</summary>
internal sealed record StoppedForwarding(long TenantId, string Mailbox, int Rules);

/// <summary>
/// Creating and shaping mailboxes: the default folders, addresses (aliases), the owner and the tenant's "Unassigned" bucket. Who may work in a
/// mailbox is a matter of <see cref="MailboxAccessService"/>, message handling lives in <see cref="MailStore"/>. The address of an own mailbox signs its owner in, so whatever gives a
/// mailbox an address or an owner asks <see cref="AccountNames"/> under its lock.
/// </summary>
public sealed class MailboxService
{
    public const string NoMailbox = "The mailbox does not exist.";
    public const string NameMissing = "Name is required.";
    public const string NameTooLong = "The name is too long.";
    public const string AddressTaken = "This address is already taken.";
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
        long tenant = tenantId ?? _current.TenantId ?? throw new InvalidOperationException("There is no company to create the mailbox in.");

        if (ownerUserId is long owner && !await BelongsToTenantAsync(owner, tenant))
        {
            throw new InvalidOperationException("The owner of a mailbox has to belong to its company.");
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
        string? error = NameErrorOf(name) ?? (ownerUserId is long owner ? await CheckOwnerAsync(owner, tenant, cancel) : null);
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

    /// <summary>What is wrong with the name of a mailbox (a key), or null.</summary>
    public static string? NameErrorOf(string? name)
        => string.IsNullOrWhiteSpace(name) ? NameMissing : name.Trim().Length > UserService.NameLength ? NameTooLong : null;

    /// <summary>Saves the general data of a mailbox of the open tenant. Returns what is wrong (a key) or null.</summary>
    public async Task<string?> SaveAsync(long id, MailboxInput input, CancellationToken cancel = default)
    {
        Mailbox? mailbox = await _db.Mailboxes.FirstOrDefaultAsync(m => m.Id == id && m.Type != MailboxType.Unassigned, cancel);
        if (mailbox is null || NameErrorOf(input.Name) is not null)
        {
            return mailbox is null ? NoMailbox : NameErrorOf(input.Name);
        }

        bool switched = mailbox.IsActive != input.IsActive;
        mailbox.Name = input.Name.Trim();
        mailbox.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        mailbox.IsActive = input.IsActive;
        mailbox.QuotaBytes = input.QuotaBytes;
        await _db.SaveChangesAsync(cancel);
        if (switched)
        {
            Invalidate(await WhoOpensAsync(mailbox, cancel));
        }

        return null;
    }

    /// <summary>
    /// Deletes a mailbox of the open tenant with its folders, messages, addresses and accesses (cascading in the database). Its addresses were names
    /// its owner signs in with, so their session is read again. Returns whether it was there.
    /// </summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken cancel = default)
    {
        Mailbox? mailbox = await GetAsync(id, cancel);
        if (mailbox is null || mailbox.Type == MailboxType.Unassigned)
        {
            return false;
        }

        IReadOnlyList<long> people = await WhoOpensAsync(mailbox, cancel);
        await _db.Mailboxes.Where(m => m.Id == id).ExecuteDeleteAsync(cancel);
        Invalidate(people);
        await _log.InfoAsync(ActivityCategory.Admin, $"The mailbox '{mailbox.Name}' was deleted.", tenantId: mailbox.TenantId, userId: _current.UserId);
        return true;
    }

    /// <summary>The owner and everybody who was given access: their sessions know whether there is a mailbox for them.</summary>
    private async Task<IReadOnlyList<long>> WhoOpensAsync(Mailbox mailbox, CancellationToken cancel)
    {
        List<long> people = await _db.MailboxPermissions.Where(p => p.MailboxId == mailbox.Id).Select(p => p.UserId).ToListAsync(cancel);
        return mailbox.OwnerUserId is long owner ? [owner, .. people] : people;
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
        if (domainOf != tenantId && !registerDomain)
        {
            // Whether another tenant has the domain is not told: anybody could find out here who else is on this server.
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

    /// <summary>Makes an address the primary one of its mailbox. Returns false for one that is not there, and for a catch-all.</summary>
    public async Task<bool> MakePrimaryAsync(long mailboxId, long addressId, CancellationToken cancel = default)
    {
        List<MailboxAlias> aliases = await _db.MailboxAliases.Where(a => a.MailboxId == mailboxId).ToListAsync(cancel);
        if (aliases.Find(a => a.Id == addressId) is not { IsCatchAll: false })
        {
            return false;
        }

        aliases.ForEach(a => a.IsPrimary = a.Id == addressId);
        await _db.SaveChangesAsync(cancel);
        InvalidateOwner(await OwnerNowAsync(mailboxId));   // the shell shows it as their address in this tenant
        return true;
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

    private void Invalidate(IReadOnlyList<long> userIds)
    {
        foreach (long userId in userIds)
        {
            _cache.InvalidateUser(userId);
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
            string from = await AccountNameAsync(change.Before, cancel), to = await AccountNameAsync(change.After, cancel);
            await _log.InfoAsync(
                ActivityCategory.Admin, $"The owner of the mailbox '{change.Forwarding.Mailbox}' was changed from {from} to {to}.",
                tenantId: change.Forwarding.TenantId, userId: _current.UserId);
            await TellAsync(change);
        }

        return null;
    }

    /// <summary>What somebody signs in with, for the log; "–": nobody.</summary>
    private async Task<string> AccountNameAsync(long? userId, CancellationToken cancel)
        => (userId is long id ? await _db.Users.IgnoreQueryFilters().Where(u => u.Id == id).Select(u => u.Email ?? u.Username).FirstOrDefaultAsync(cancel) : null) ?? "–";

    /// <summary>
    /// Whether a personal mailbox may go to this person (null: to nobody). Returns what is wrong (a key) or null, and which address of the mailbox somebody
    /// else signs in with, when that is it: usually the owner of today with their own. A page looks before it asks, the change looks again under the lock.
    /// </summary>
    public async Task<(string? Error, string? Address)> CheckNewOwnerAsync(Mailbox mailbox, long? userId, CancellationToken cancel = default)
    {
        if (userId is long next && await CheckOwnerAsync(next, mailbox.TenantId, cancel) is { } wrong)
        {
            return (wrong, null);
        }

        foreach (string address in await GetAddressesAsync(mailbox.Id, cancel))
        {
            if (await _names.CheckMailboxAddressAsync(address, userId, cancel) is { } taken)
            {
                return (taken, address);
            }
        }

        return (null, null);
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

        (string? error, _) = await CheckNewOwnerAsync(mailbox, userId, cancel);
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

    /// <summary>The mailboxes of the open tenant a query is about, "Unassigned" too.</summary>
    internal IQueryable<Mailbox> Matching(MailboxQuery query)
    {
        IQueryable<Mailbox> boxes = _db.Mailboxes.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = Pager.ContainsPattern(query.Search);
            long[] people = query.People?.ToArray() ?? [];
            boxes = boxes.Where(m => EF.Functions.ILike(m.Name, pattern, "\\")
                                     || _db.MailboxAliases.Any(a => a.MailboxId == m.Id && EF.Functions.ILike(a.Address, pattern, "\\"))
                                     || (m.OwnerUserId != null && people.Contains(m.OwnerUserId.Value))
                                     || _db.MailboxPermissions.Any(p => p.MailboxId == m.Id && people.Contains(p.UserId)));
        }

        boxes = query.Type is { } type ? boxes.Where(m => m.Type == type) : boxes;
        return query.Status switch
        {
            "active" => boxes.Where(m => m.IsActive),
            "inactive" => boxes.Where(m => !m.IsActive),
            _ => boxes,
        };
    }

    /// <summary>One page of the mailboxes of the open tenant, and how many there are in all.</summary>
    public Task<PageResult<MailboxRow>> ListAsync(MailboxQuery query)
        => Order(Matching(query), query.Sort)
            .Select(m => new MailboxRow(
                m.Id, m.Name, m.Type, m.IsActive, m.OwnerUserId != null,
                _db.MailboxAliases.Where(a => a.MailboxId == m.Id && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                    .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).Select(a => a.Address).FirstOrDefault(),
                _db.MailboxAliases.Count(a => a.MailboxId == m.Id),
                _db.MailMessages.Count(x => x.MailboxId == m.Id),
                _db.MailMessages.Where(x => x.MailboxId == m.Id && x.Storage == MessageStorage.Local).Sum(x => x.SizeBytes),
                m.QuotaBytes))
            .ToPageAsync(query.Page, query.PageSize);

    private IQueryable<Mailbox> Order(IQueryable<Mailbox> boxes, string? sort)
    {
        IOrderedQueryable<Mailbox> last = boxes.OrderBy(m => m.Type == MailboxType.Unassigned);
        return (sort switch
        {
            "name_desc" => last.ThenByDescending(m => m.Name),
            "messages_desc" => last.ThenByDescending(m => _db.MailMessages.Count(x => x.MailboxId == m.Id)).ThenBy(m => m.Name),
            "size_desc" => last.ThenByDescending(m => _db.MailMessages.Where(x => x.MailboxId == m.Id && x.Storage == MessageStorage.Local).Sum(x => x.SizeBytes)).ThenBy(m => m.Name),
            "created_desc" => last.ThenByDescending(m => m.CreateDate),
            _ => last.ThenBy(m => m.Name),
        }).ThenBy(m => m.Id);
    }

    /// <summary>A mailbox of the open tenant ("Unassigned" too), or null. Not tracked.</summary>
    public Task<Mailbox?> GetAsync(long id, CancellationToken cancel = default) => _db.Mailboxes.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, cancel);

    /// <summary>The addresses of a mailbox of the open tenant with what each may do, the primary one first.</summary>
    public async Task<IReadOnlyList<AddressRow>> ListAddressesAsync(long id, CancellationToken cancel = default)
        => (await _db.MailboxAliases.AsNoTracking().Include(a => a.SendAccount).Where(a => a.MailboxId == id)
                .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).ToListAsync(cancel))
            .ConvertAll(a => new AddressRow(a.Id, a.Address, a.IsPrimary, a.IsCatchAll, a.CanSend, a.SendAccountId, a.SendAccount?.Name));

    /// <summary>The domains of the open tenant an address can have, the one that was there first at the top.</summary>
    public Task<List<string>> ListDomainsAsync(CancellationToken cancel = default)
        => _db.Domains.AsNoTracking().Where(d => d.IsActive).OrderBy(d => d.Id).Select(d => d.Name).ToListAsync(cancel);

    /// <summary>The external accounts of the open tenant that can send for an address.</summary>
    public async Task<IReadOnlyList<PickItem>> ListSendAccountsAsync(CancellationToken cancel = default)
        => await _db.MailAccounts.AsNoTracking().Where(a => a.SendHost != null && a.SendHost != string.Empty).OrderBy(a => a.Name)
            .Select(a => new PickItem(a.Id, a.Name, a.Address, false)).ToListAsync(cancel);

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
