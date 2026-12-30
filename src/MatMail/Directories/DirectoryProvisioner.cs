using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Directories;

/// <summary>
/// A password that the directory accepted a moment ago. IMAP and SMTP clients sign in again and again (every folder, every send), and each
/// sign-in would be a round trip to the directory: this remembers a success for two minutes, per user and password (only a keyed hash is kept).
/// A password that the directory has changed since works for that long at most; nothing else is remembered, and the web never uses it.
/// </summary>
public sealed class DirectoryPasswordCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<long, (byte[] Hash, DateTime Until)> _entries = new();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    private byte[] Hash(string password) => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(password));

    public bool Knows(long userId, string password)
        => _entries.TryGetValue(userId, out var entry) && entry.Until > DateTime.UtcNow && CryptographicOperations.FixedTimeEquals(entry.Hash, Hash(password));

    public void Remember(long userId, string password) => _entries[userId] = (Hash(password), DateTime.UtcNow + Lifetime);

    public void Forget(long userId) => _entries.TryRemove(userId, out _);
}

/// <summary>
/// The users of a directory: the ones MatMail has made from its entries, how they sign in (the password is the directory's, never stored here),
/// how they are kept in step with it. Everything that creates or changes such a user is here.
/// <para>
/// A person is written in a scope and a transaction of their own, at the company the directory belongs to: whoever signs in or confirms a password may
/// work in another one, whose context refuses to write the row, and what is wrong with one person must not stop the others.
/// </para>
/// </summary>
public sealed class DirectoryProvisioner
{
    public static readonly string NoUsableName = Texts.TextKey("The directory has no usable name for this entry.");
    public static readonly string HereAlready = Texts.TextKey("There is already a person with this address.");
    public static readonly string HasDirectory = Texts.TextKey("This person signs in through a directory already.");
    public static readonly string NotStorable = Texts.TextKey("What the directory says could not be saved.");
    public static readonly string MoreRights = Texts.TextKey("Only somebody with the same rights can change this directory.");

    private const int MaxLoginLength = 320;

    private readonly MatMailDbContext _db;
    private readonly AccountNames _names;
    private readonly DirectoryService _directories;
    private readonly MailboxService _mailboxes;
    private readonly PasswordHasher<User> _hasher;
    private readonly ActivityLogger _log;
    private readonly DirectoryPasswordCache _cache;
    private readonly SessionCache _sessions;
    private readonly DirectoryAttemptLimiter _limiter;
    private readonly CurrentUser _current;
    private readonly IServiceScopeFactory _scopes;
    private readonly AppDeviceRevocation _devices;

    public DirectoryProvisioner(
        MatMailDbContext db, AccountNames names, DirectoryService directories, MailboxService mailboxes, PasswordHasher<User> hasher, ActivityLogger log, DirectoryPasswordCache cache,
        SessionCache sessions, DirectoryAttemptLimiter limiter, CurrentUser current, IServiceScopeFactory scopes, AppDeviceRevocation devices)
    {
        _db = db;
        _names = names;
        _directories = directories;
        _mailboxes = mailboxes;
        _hasher = hasher;
        _log = log;
        _cache = cache;
        _sessions = sessions;
        _limiter = limiter;
        _current = current;
        _scopes = scopes;
        _devices = devices;
    }

    /// <summary>Whether any directory could let somebody in who has no user yet (the sign-in asks only then).</summary>
    public Task<bool> AnyOpenDirectoryAsync(CancellationToken cancel = default)
        => _db.DirectoryConnections.IgnoreQueryFilters().AnyAsync(d => d.IsActive && d.CreateUsersOnSignIn, cancel);

    /// <summary>
    /// Why the person at the page may not change or delete a directory (a key), or null when they may. One that signs in a platform administrator belongs
    /// to the platform, and one that signs in somebody with more rights, or gives them to new people, to those who have them: whoever points it at a server
    /// of their own signs in as that person, or as somebody new with these rights.
    /// </summary>
    public async Task<string?> FixedBecauseAsync(long directoryId, CancellationToken cancel = default)
    {
        if (_current.IsSystemAdmin)
        {
            return null;
        }

        if (await _db.Users.IgnoreQueryFilters().AnyAsync(u => u.DirectoryId == directoryId && u.IsSystemAdmin, cancel))
        {
            return UserService.OnlyPlatform;
        }

        List<string[]> held = await _db.UserRoles.IgnoreQueryFilters().Where(ur => ur.User!.DirectoryId == directoryId && ur.Role!.TenantId == ur.User.TenantId)
            .Select(ur => ur.Role!.Permissions).ToListAsync(cancel);
        long[]? given = await _db.DirectoryConnections.Where(d => d.Id == directoryId).Select(d => d.DefaultRoleIds).FirstOrDefaultAsync(cancel);
        return held.TrueForAll(HoldsAll) && (given is null || await MayHandOutAsync(given, cancel: cancel)) ? null : MoreRights;
    }

    /// <summary>
    /// Deletes a directory of the open company. Its people stay, without a password: the one they had was the directory's. Whoever it has locked out stays
    /// locked out (they have left, and an app password of theirs would work again), until an administrator gives them a password. False: there is no such directory.
    /// </summary>
    public async Task<bool> DeleteAsync(long directoryId, CancellationToken cancel = default)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        List<long> people = await _db.Users.Where(u => u.DirectoryId == directoryId).Select(u => u.Id).ToListAsync(cancel);
        await _db.Users.Where(u => u.DirectoryId == directoryId).ExecuteUpdateAsync(set => set.SetProperty(u => u.PasswordHash, string.Empty), cancel);
        var directory = await _db.DirectoryConnections.Where(d => d.Id == directoryId).Select(d => new { d.Name, d.TenantId }).FirstOrDefaultAsync(cancel);
        if (directory is null || await _db.DirectoryConnections.Where(d => d.Id == directoryId).ExecuteDeleteAsync(cancel) == 0)
        {
            return false;
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        people.ForEach(Forget);
        await _log.InfoAsync(ActivityCategory.Admin, $"The directory '{directory.Name}' was deleted.", tenantId: directory.TenantId, userId: _current.UserId);
        return true;
    }

    /// <summary>Says in the log of the company who made or changed a directory: it decides who signs in there, and which roles they get.</summary>
    public Task LogSavedAsync(DirectoryConnection dir, bool isNew)
        => _log.InfoAsync(
            ActivityCategory.Admin, isNew ? $"The directory '{dir.Name}' was created." : $"The directory '{dir.Name}' was changed.", tenantId: dir.TenantId, userId: _current.UserId);

    /// <summary>Whether the person at the page holds what these roles of the open company give: a directory is no way to rights that nobody gave them.</summary>
    /// <param name="already">A directory that gives new people its roles anyway: those are no question any more, somebody who holds them has decided it.</param>
    public async Task<bool> MayHandOutAsync(long[] roleIds, DirectoryConnection? already = null, CancellationToken cancel = default)
    {
        HashSet<long> given = already is null ? [] : (await RolesOfAsync(already.DefaultRoleIds, cancel)).Select(r => r.Id).ToHashSet();
        return (await RolesOfAsync(roleIds, cancel)).TrueForAll(r => given.Contains(r.Id) || HoldsAll(r.Permissions));
    }

    /// <summary>The roles of the open company the person at the page may choose for the people of a directory: what they may hand out, and what it gives already.</summary>
    public async Task<IReadOnlyList<Role>> ListRolesAsync(DirectoryConnection? directory, CancellationToken cancel = default)
        => (await _db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancel)).FindAll(r => HoldsAll(r.Permissions) || directory?.DefaultRoleIds.Contains(r.Id) == true);

    /// <summary>The role people get when none is chosen.</summary>
    public async Task<RoleLabel> RoleOfEverybodyAsync(CancellationToken cancel = default)
        => (await RolesOfAsync([], cancel)).FirstOrDefault() is { } role ? RoleLabel.Of(role) : new RoleLabel(TenantService.UserRoleName, IsBuiltIn: true);

    /// <summary>What <see cref="SetRolesAsync"/> would give: these roles of the open company, or the one of everybody when there are none.</summary>
    private Task<List<Role>> RolesOfAsync(long[] roleIds, CancellationToken cancel)
        => _db.Roles.AsNoTracking().Where(r => roleIds.Length == 0 ? r.Name == TenantService.UserRoleName : roleIds.Contains(r.Id)).ToListAsync(cancel);

    /// <summary>Mail alone does not count: whoever manages the directory may have none.</summary>
    private bool HoldsAll(string[] permissions) => _current.IsSystemAdmin || permissions.All(p => p == Permissions.MailUse || _current.Can(p));

    /// <summary>The name the directory knows the person by.</summary>
    private static string LoginOf(User user) => user.Username ?? user.AccountName;

    /// <summary>The address the directory gives an entry, as MatMail stores it; null when the mapper has no attribute for it or the entry no value.</summary>
    private static string? AddressOf(DirectoryConnection dir, DirectoryUser entry)
        => !string.IsNullOrWhiteSpace(dir.EmailAttribute) && AccountNames.Normalize(entry.Email) is { Length: > 0 } address ? address : null;

    /// <summary>A contact address may be from before MatMail wrote it in lower case.</summary>
    private static bool IsContactOf(User user, string address) => AccountNames.Normalize(user.ContactEmail) == address;

    /// <summary>
    /// Whether an entry that was found by the login or the name of a user is another person: an entry keeps its id wherever it moves and whatever it is
    /// called, so one with another id only got the login of somebody who has left. The same name proves nothing: many directories make it from the login.
    /// </summary>
    private static bool IsSomebodyElse(string? uidHere, DirectoryUser entry)
        => !string.IsNullOrEmpty(uidHere) && !string.IsNullOrEmpty(entry.Uid) && uidHere != entry.Uid;

    /// <summary>The entry where the one of the user was the last time; null when there is none, or that of somebody else by now.</summary>
    private async Task<DirectoryUser?> ReadEntryAsync(DirectoryConnection dir, User user, CancellationToken cancel)
        => !string.IsNullOrWhiteSpace(user.DirectoryDn) && await _directories.ReadUserAsync(dir, user.DirectoryDn, cancel) is { } entry && !IsSomebodyElse(user.DirectoryUid, entry)
            ? entry
            : null;

    /// <summary>The person behind a typed login, for the limits: the directory counts wrong passwords per person, whichever of their logins was typed.</summary>
    private static string PersonKey(DirectoryConnection dir, DirectoryUser entry) => $"{dir.Id}|{entry.Dn}";

    private Task<DirectoryConnection?> ConnectionOfAsync(User user, CancellationToken cancel)
        => user.DirectoryId is long id ? _db.DirectoryConnections.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.Id == id, cancel) : Task.FromResult<DirectoryConnection?>(null);

    /// <summary>Does something in a scope of its own, at the company it belongs to.</summary>
    private async Task<T> AtHomeAsync<T>(long tenantId, Func<DirectoryProvisioner, Task<T>> work)
    {
        await using AsyncServiceScope scope = _scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystemInTenant(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>());
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The password of a user of a directory
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the directory takes this password for the user, and still lets the person in (they are there, enabled, in the group).
    /// A success refreshes what the directory says of them. <paramref name="mayRemember"/>: a success of a minute ago counts (IMAP, SMTP).
    /// </summary>
    public async Task<bool> VerifyAsync(User user, string password, bool mayRemember, CancellationToken cancel = default)
    {
        if (mayRemember && _cache.Knows(user.Id, password))
        {
            return true;
        }

        DirectoryConnection? dir = await ConnectionOfAsync(user, cancel);
        if (dir is null || !dir.IsActive)
        {
            await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in refused: the directory of '{user.AccountName}' is not available (deleted or switched off).", tenantId: user.TenantId, userId: user.Id);
            return false;
        }

        try
        {
            DirectoryUser? entry = await ReadEntryAsync(dir, user, cancel);
            if (entry is null)
            {
                // moved there since the last time, or never seen with a name: by the login
                DirectoryLookup found = await _directories.FindUserAsync(dir, LoginOf(user), cancel);
                entry = found.User;
                if (entry is null)
                {
                    await _log.WarnAsync(
                        ActivityCategory.Auth,
                        found.NotAllowed ? $"Sign-in refused: '{user.AccountName}' is not in the group of the directory '{dir.Name}'." : $"Sign-in refused: '{user.AccountName}' is not in the directory '{dir.Name}' any more.",
                        tenantId: user.TenantId, userId: user.Id);
                    return false;
                }

                if (IsSomebodyElse(user.DirectoryUid, entry))
                {
                    await _log.WarnAsync(
                        ActivityCategory.Auth, $"Sign-in refused: the login of '{user.AccountName}' belongs to somebody else in the directory '{dir.Name}' now.",
                        tenantId: user.TenantId, userId: user.Id);
                    return false;
                }
            }

            if (entry.Disabled)
            {
                await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in refused: the account of '{user.AccountName}' is disabled in the directory '{dir.Name}'.", tenantId: user.TenantId, userId: user.Id);
                return false;
            }

            if (!await TryPasswordAsync(dir, entry, password, null, cancel))
            {
                return false;
            }

            // Not while the caller has a transaction open: it may hold the lock of the names, and the scope that writes would wait for it forever.
            if (!IsInStep(dir, entry, user) && _db.Database.CurrentTransaction is null)
            {
                await KeepInStepAsync(dir, entry, user, cancel);
            }

            if (mayRemember)
            {
                _cache.Remember(user.Id, password);
            }

            return true;
        }
        catch (DirectoryException ex)
        {
            await _log.ErrorAsync(ActivityCategory.Auth, $"The directory '{dir.Name}' could not check the sign-in of '{user.AccountName}'.", ex.Message, user.TenantId, user.Id);
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Somebody who has no user yet
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A login without a user: when a directory knows the person, lets them in and takes their password, they get a user (made from the entry,
    /// like <see cref="CreateUserAsync"/> does) and this returns it – verified already. Null when no directory takes them.
    /// </summary>
    /// <param name="companyId">The company whose sign-in page it is; null: the page of the installation, IMAP or SMTP.</param>
    public async Task<User?> SignInNewAsync(string login, string password, long? companyId, string? remoteIp, CancellationToken cancel = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            return null;   // no password is no sign-in, and nothing to ask the directory (nor to count: it cannot lock anybody there)
        }

        List<DirectoryConnection> directories = await DirectoriesForAsync(login, companyId, cancel);
        if (directories.Count == 0)
        {
            return null;   // nobody is asked: nothing to count
        }

        // Every wrong password is a failed sign-in at the directory too (see DirectoryAttemptLimiter).
        if (_limiter.IsBlocked(login, remoteIp))
        {
            await _log.WarnAsync(
                ActivityCategory.Auth, $"Sign-in refused: too many failures for '{Shorten(login)}'; the directories are not asked for a while.", remoteIp: remoteIp);
            return null;
        }

        bool wrongPassword = false, unreachable = false;
        foreach (DirectoryConnection dir in directories)
        {
            try
            {
                DirectoryLookup found = await _directories.FindUserAsync(dir, login, cancel);
                if (found.User is not { } entry || entry.Disabled)
                {
                    continue;
                }

                if (!await TryPasswordAsync(dir, entry, password, remoteIp, cancel))
                {
                    wrongPassword = true;
                    continue;
                }

                (User? user, string? error) = await ReceiveAsync(dir, entry, cancel);
                if (user is not null)
                {
                    _limiter.Forget(login);
                    return user;
                }

                await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in of '{entry.Login}' from the directory '{dir.Name}' failed: {error}", tenantId: dir.TenantId, remoteIp: remoteIp);
            }
            catch (DirectoryException ex)
            {
                unreachable = true;
                await _log.ErrorAsync(ActivityCategory.Auth, $"The directory '{dir.Name}' could not be asked for a sign-in.", ex.Message, dir.TenantId, remoteIp: remoteIp);
            }
        }

        if (wrongPassword)
        {
            _limiter.RecordWrongPassword(login, remoteIp);
        }
        else if (!unreachable)
        {
            _limiter.RecordUnknown(remoteIp);   // a directory that does not answer is nobody's fault
        }

        return null;
    }

    /// <summary>
    /// Whether it is the password of the person. After too many wrong ones, whoever typed them and by whatever login, the directory is not asked for a while:
    /// it would lock the person out of everything else. The lockout of a user here is not enough for that, it is written after the answer.
    /// </summary>
    private async Task<bool> TryPasswordAsync(DirectoryConnection dir, DirectoryUser entry, string password, string? remoteIp, CancellationToken cancel)
    {
        string person = PersonKey(dir, entry);
        using (await _limiter.TakeTurnAsync(person, cancel))
        {
            if (!_limiter.IsBlocked(person, null))
            {
                if (await _directories.VerifyPasswordAsync(dir, entry.Dn, password, cancel))
                {
                    _limiter.Forget(person);
                    return true;
                }

                _limiter.RecordWrongPassword(person, null);
                return false;
            }
        }

        await _log.WarnAsync(
            ActivityCategory.Auth, $"Sign-in refused: too many failures for '{Shorten(entry.Login)}'; the directories are not asked for a while.", remoteIp: remoteIp);
        return false;
    }

    /// <summary>
    /// The directories that may see a typed password: those of one company, and only when it is clear which one the person means. The directory of
    /// another company would get the password of somebody who has nothing to do with it.
    /// </summary>
    private async Task<List<DirectoryConnection>> DirectoriesForAsync(string login, long? companyId, CancellationToken cancel)
    {
        List<DirectoryConnection> active = await _db.DirectoryConnections.IgnoreQueryFilters()
            .Where(d => d.IsActive && _db.Tenants.Any(t => t.Id == d.TenantId && t.IsActive))
            .OrderBy(d => d.Id).ToListAsync(cancel);
        string name = AccountNames.Normalize(login);
        if (!active.Exists(d => d.CreateUsersOnSignIn) || (!name.Contains('@') && await _db.Users.IgnoreQueryFilters().AnyAsync(u => u.Username == name, cancel)))
        {
            return [];   // the username is somebody's of another company, who has only opened the wrong page: nobody new could have it
        }

        long? company = await CompanyOfAsync(login, companyId, active, cancel);
        return active.Where(d => d.CreateUsersOnSignIn && d.TenantId == company).ToList();
    }

    /// <summary>
    /// The company a typed name belongs to; null: nobody can tell. An address belongs to the company whose confirmed domain it has, even when it is typed on
    /// the sign-in page of another one. Every other name typed on the page of a company is one of its people. Typed anywhere else it says something only while a
    /// single company has a directory (also one that lets in only people who were imported: who is not yet may type the name all the same), and an address of
    /// a domain nobody has confirmed only while there is a single company at all.
    /// </summary>
    private async Task<long?> CompanyOfAsync(string login, long? pageOf, List<DirectoryConnection> active, CancellationToken cancel)
    {
        string domain = MailAddresses.DomainOf(login);
        long? owner = domain.Length == 0
            ? null
            : await _db.Domains.IgnoreQueryFilters().Where(d => d.Name == domain && d.VerifiedDate != null).Select(d => (long?)d.TenantId).FirstOrDefaultAsync(cancel);
        if (owner is not null)
        {
            return pageOf is null || pageOf == owner ? owner : null;
        }

        if (pageOf is not null)
        {
            return pageOf;
        }

        long[] companies = active.Select(d => d.TenantId).Distinct().ToArray();
        bool clear = companies.Length == 1 && (!login.Contains('@') || await _db.Tenants.CountAsync(cancel) == 1);
        return clear ? companies[0] : null;
    }

    /// <summary>The user of an entry whose password was right: the one they are already, under the login they had before, or a new one.</summary>
    private async Task<(User? User, string? Error)> ReceiveAsync(DirectoryConnection dir, DirectoryUser entry, CancellationToken cancel)
    {
        if (await FindLinkedAsync(dir, entry, cancel) is { } known)
        {
            await KeepInStepAsync(dir, entry, known, cancel);
            return (known, null);
        }

        string? error = await AtHomeAsync(dir.TenantId, async home => (await home.CreateUserAsync(dir, entry, cancel: cancel)).Error);
        return (await FindLinkedAsync(dir, entry, cancel), error);   // also when the same new person signed in twice at once and the other request has made the user
    }

    private static string Shorten(string text) => text.Length > 100 ? text[..100] + "…" : text;

    /// <summary>The user that was made from this person of the directory: found by the stable id of the entry, else by its name while no id is known. Null when there is none.</summary>
    private async Task<User?> FindLinkedAsync(DirectoryConnection dir, DirectoryUser entry, CancellationToken cancel)
    {
        IQueryable<User> mine = _db.Users.IgnoreQueryFilters().Where(u => u.DirectoryId == dir.Id);
        bool hasId = !string.IsNullOrEmpty(entry.Uid);
        if (hasId && await mine.FirstOrDefaultAsync(u => u.DirectoryUid == entry.Uid, cancel) is { } byUid)
        {
            return byUid;
        }

        return await mine.FirstOrDefaultAsync(u => u.DirectoryDn == entry.Dn && (!hasId || string.IsNullOrEmpty(u.DirectoryUid)), cancel);
    }

    /// <summary>
    /// Who of these people is here already, by the name of the entry: linked with this directory, a user of the company with the login as username, or
    /// a local one who has the address the directory gives the entry (of the account or of the own mailbox). Nobody is made a second time.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, KnownPerson>> FindHereAsync(DirectoryConnection dir, IReadOnlyCollection<DirectoryUser> people, CancellationToken cancel = default)
    {
        string[] names = people.SelectMany(p => new[] { AccountNames.Normalize(p.Login), AddressOf(dir, p) }).OfType<string>().Distinct().ToArray();
        string?[] uids = people.Select(p => p.Uid).Where(uid => !string.IsNullOrEmpty(uid)).ToArray();
        string?[] dns = people.Select(p => (string?)p.Dn).ToArray();

        var users = await _db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == dir.TenantId
                        && ((u.DirectoryId == dir.Id && (uids.Contains(u.DirectoryUid) || dns.Contains(u.DirectoryDn))) || names.Contains(u.Username) || names.Contains(u.Email)))
            .OrderBy(u => u.Id)
            .Select(u => new { u.Id, u.DisplayName, u.Username, u.Email, u.DirectoryId, u.DirectoryUid, u.DirectoryDn })
            .ToListAsync(cancel);
        var owners = await _db.MailboxAliases.IgnoreQueryFilters().AsNoTracking()
            .Where(a => names.Contains(a.Address) && a.TenantId == dir.TenantId && a.Mailbox!.Type == MailboxType.Personal
                        && a.Mailbox.OwnerUser!.TenantId == dir.TenantId && a.Mailbox.OwnerUser.DirectoryId == null)
            .Select(a => new { a.Address, Owner = new { a.Mailbox!.OwnerUser!.Id, a.Mailbox.OwnerUser.DisplayName } })
            .ToListAsync(cancel);

        KnownPerson? Find(DirectoryUser person)
        {
            string login = AccountNames.Normalize(person.Login);
            var user = users.FirstOrDefault(u => u.DirectoryId == dir.Id && !string.IsNullOrEmpty(person.Uid) && u.DirectoryUid == person.Uid)
                       ?? users.FirstOrDefault(u => u.DirectoryId == dir.Id && u.DirectoryDn == person.Dn && !IsSomebodyElse(u.DirectoryUid, person))
                       ?? users.FirstOrDefault(u => u.Username == login);
            if (user is not null)
            {
                bool somebodyElse = user.DirectoryId == dir.Id && IsSomebodyElse(user.DirectoryUid, person);
                return new KnownPerson(user.Id, user.DisplayName, user.DirectoryId, ByAddress: false, somebodyElse);
            }

            string[] addresses = new[] { login, AddressOf(dir, person) }.OfType<string>().Where(name => name.Contains('@')).ToArray();
            if (users.FirstOrDefault(u => u.DirectoryId is null && (addresses.Contains(u.Email) || addresses.Contains(u.Username))) is { } local)
            {
                return new KnownPerson(local.Id, local.DisplayName, null, ByAddress: true);
            }

            return owners.FirstOrDefault(o => addresses.Contains(o.Address)) is { } mailbox ? new KnownPerson(mailbox.Owner.Id, mailbox.Owner.DisplayName, null, ByAddress: true) : null;
        }

        var here = new Dictionary<string, KnownPerson>(StringComparer.OrdinalIgnoreCase);
        foreach (DirectoryUser person in people)
        {
            if (Find(person) is { } known)
            {
                here[person.Dn] = known;
            }
        }

        return here;
    }

    /// <summary>Makes the user of an entry: the fields the mapper gives, the roles of the connection, a mailbox when it says so. A user of the directory has no password of their own.</summary>
    /// <param name="roleIds">Instead of the roles of the connection (the import page lets the administrator choose).</param>
    /// <param name="createMailbox">Instead of what the connection says.</param>
    /// <returns><c>Error</c>: why there is no user (a key). <c>Mailbox</c>: why the user who was made has no mailbox yet, or one without an address (a key).</returns>
    public async Task<(User? User, string? Error, string? Mailbox)> CreateUserAsync(
        DirectoryConnection dir, DirectoryUser entry, long[]? roleIds = null, bool? createMailbox = null, CancellationToken cancel = default)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        string login = AccountNames.Normalize(entry.Login);
        bool hereAlready = (await FindHereAsync(dir, [entry], cancel)).TryGetValue(entry.Dn, out KnownPerson? known) && known.ByAddress;
        if ((hereAlready ? HereAlready : await CheckLoginAsync(dir, login, null, cancel)) is { } refusal)
        {
            return (null, refusal, null);   // also when the same new person signed in twice at once and the other request was faster
        }

        var user = new User
        {
            TenantId = dir.TenantId,
            Username = login,
            IsActive = true,
            DirectoryId = dir.Id,
        };
        await ApplyAsync(dir, entry, user, cancel);
        user.PasswordHash = _hasher.HashPassword(user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)));   // never told to anybody: the directory is asked
        _db.Users.Add(user);
        if (await SaveAsync(dir, login, null, cancel) is { } notSaved)
        {
            return (null, notSaved, null);
        }

        await SetRolesAsync(user, roleIds ?? dir.DefaultRoleIds, cancel);
        (bool hasMailbox, string? missing) = createMailbox ?? dir.CreateMailbox ? await CreateMailboxAsync(dir, entry, user, cancel) : (false, null);
        if (user.Email is { } email && await _names.IsProvenByMailboxAsync(user.Id, email, cancel))
        {
            user.SetEmail(email, DateTime.UtcNow);
            await _db.SaveChangesAsync(cancel);
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        await _log.InfoAsync(ActivityCategory.Admin, $"User '{login}' was made from the directory '{dir.Name}'.", tenantId: dir.TenantId, userId: user.Id);
        if (missing is not null)
        {
            await _log.WarnAsync(
                ActivityCategory.Admin, hasMailbox ? $"The mailbox of '{user.AccountName}' has no address: {missing}" : $"'{user.AccountName}' has no mailbox yet: {missing}",
                tenantId: dir.TenantId, userId: user.Id);
        }

        return (user, null, missing);
    }

    /// <summary>
    /// A local user signs in through the directory from now on: the entry is the same person (the same login or address). The password of the
    /// directory counts and the old one never again, not even if the user is let go of the directory later; the open sessions end, so that
    /// the next sign-in is one of the new kind. Returns what is wrong (a key), or null.
    /// </summary>
    public async Task<string?> LinkAsync(DirectoryConnection dir, DirectoryUser entry, User user, CancellationToken cancel = default)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        await _db.Entry(user).ReloadAsync(cancel);   // the page has read them before the lock
        string login = AccountNames.Normalize(entry.Login);
        if (await CheckLinkAsync(dir, login, user, cancel) is { } refusal)
        {
            return refusal;
        }

        user.Username = login;   // known by the address: the directory finds the person by the login, and another username may be somebody else's there
        await ApplyAsync(dir, entry, user, cancel);
        user.DirectoryId = dir.Id;
        user.DirectoryDisabledDate = null;
        user.MustChangePassword = false;
        user.PasswordHash = _hasher.HashPassword(user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)));
        if (await SaveAsync(dir, login, user.Id, cancel) is { } notSaved)
        {
            return notSaved;
        }

        await EndSessionsAsync(user.Id, cancel);
        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        Forget(user.Id);
        await _log.InfoAsync(ActivityCategory.Admin, $"User '{user.AccountName}' signs in through the directory '{dir.Name}' from now on.", tenantId: dir.TenantId, userId: user.Id);
        return null;
    }

    private async Task<string?> CheckLinkAsync(DirectoryConnection dir, string login, User user, CancellationToken cancel)
        => _db.Entry(user).State == EntityState.Detached ? UserService.NoSuchPerson
            : user.DirectoryId is not null ? HasDirectory
            : user.TenantId != dir.TenantId ? MailboxService.NotInCompany
            : user.IsSystemAdmin && !_current.IsSystemAdmin ? UserService.OnlyPlatform   // the directory of a company would say who signs in as the platform
            : await UserService.HasMoreRightsAsync(_db, _current, user.Id, user.TenantId, cancel) ? UserService.MoreRights
            : login == user.Username ? null
            : await CheckLoginAsync(dir, login, user.Id, cancel);

    /// <summary>Whether somebody may have the login of the directory as username. Returns what is wrong (a key) or null.</summary>
    private async Task<string?> CheckLoginAsync(DirectoryConnection dir, string login, long? userId, CancellationToken cancel)
        => login.Length is 0 or > MaxLoginLength ? NoUsableName : await _names.CheckUsernameAsync(login, userId, dir.TenantId, cancel);

    /// <summary>
    /// Saves what the directory says of one person. Returns what is wrong (a key) or null: a name somebody else has, or a value that cannot be stored
    /// (longer than it may be here); the log says which. That is one person's trouble, whoever else is imported or compared goes on.
    /// </summary>
    private async Task<string?> SaveAsync(DirectoryConnection dir, string login, long? userId, CancellationToken cancel)
    {
        string why = AccountNames.TextTooLong;
        try
        {
            string? refusal = await _names.SaveAsync(cancel);
            if (refusal != AccountNames.TextTooLong)
            {
                return refusal;
            }
        }
        catch (DbUpdateException ex)
        {
            _db.ChangeTracker.Clear();
            why = ex.InnerException?.Message ?? ex.Message;
        }

        await _log.WarnAsync(ActivityCategory.Admin, $"What the directory '{dir.Name}' says of '{login}' could not be saved.", why, dir.TenantId, userId);
        return NotStorable;
    }

    private async Task SetRolesAsync(User user, long[] wanted, CancellationToken cancel)
    {
        long[] roles = wanted.Length == 0
            ? await _db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == user.TenantId && r.Name == TenantService.UserRoleName).Select(r => r.Id).ToArrayAsync(cancel)
            : await _db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == user.TenantId && wanted.Contains(r.Id)).Select(r => r.Id).ToArrayAsync(cancel);
        foreach (long role in roles)
        {
            _db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = role });
        }

        await _db.SaveChangesAsync(cancel);
    }

    /// <summary>
    /// A personal mailbox, with the address of the directory when it is one of the tenant's domains (else the mailbox has none and an administrator
    /// gives it one). None when a mailbox that has no owner any more has the address: their mail arrives there, and with an empty one of their own they
    /// could not get it. Returns whether there is one, and what is missing (a key) or null.
    /// </summary>
    private async Task<(bool Created, string? Missing)> CreateMailboxAsync(DirectoryConnection dir, DirectoryUser entry, User user, CancellationToken cancel)
    {
        string? address = AddressOf(dir, entry) is { } given && MailAddresses.IsValid(given) ? given : null;
        if (address is not null && await _db.MailboxAliases.IgnoreQueryFilters().AnyAsync(
                a => a.Address == address && a.TenantId == dir.TenantId && a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUserId == null, cancel))
        {
            return (false, _current.Can(Permissions.MailboxesManage) ? UserService.MailboxWaits : UserService.MailboxWaitsForSomebody);
        }

        Mailbox mailbox = await _mailboxes.CreateMailboxAsync(user.DisplayName, MailboxType.Personal, user.Id, dir.TenantId);
        return (true, address is null ? null : await _mailboxes.AddAddressAsync(mailbox, address, isPrimary: true));
    }

    private Task<bool> IsOurDomainAsync(DirectoryConnection dir, string address, CancellationToken cancel)
    {
        string domain = MailAddresses.DomainOf(address);
        return _db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == dir.TenantId && d.Name == domain, cancel);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Keeping in step
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A field of a user, as it is here and as the directory has it.</summary>
    private sealed record Detail(string? Here, string? There, Action<string?> Take);

    /// <summary>What keeping one person in step came to. <paramref name="Conflict"/>: what of it somebody else has here (a key), or why nothing was saved.</summary>
    private sealed record PersonChange(bool Updated = false, bool LetInAgain = false, string? Conflict = null);

    /// <summary>Where the entry is, who it is, and the fields of the mapper. What it has no attribute for, or the directory has no value for, stays as an administrator made it.</summary>
    private static Detail[] DetailsOf(DirectoryConnection dir, DirectoryUser entry, User user)
    {
        static Detail Mapped(string? attribute, string? here, string? there, Action<string?> take)
            => new(here, string.IsNullOrWhiteSpace(attribute) ? here : there ?? here, take);

        return
        [
            new Detail(user.DirectoryDn, entry.Dn, v => user.DirectoryDn = v),
            new Detail(user.DirectoryUid, entry.Uid, v => user.DirectoryUid = v),
            new Detail(user.DisplayName, entry.DisplayName.Trim(), v => user.DisplayName = v!),
            Mapped(dir.FirstNameAttribute, user.FirstName, entry.FirstName, v => user.FirstName = v),
            Mapped(dir.LastNameAttribute, user.LastName, entry.LastName, v => user.LastName = v),
            Mapped(dir.JobTitleAttribute, user.JobTitle, entry.JobTitle, v => user.JobTitle = v),
            Mapped(dir.PhoneAttribute, user.Phone, entry.Phone, v => user.Phone = v),
            Mapped(dir.MobileAttribute, user.Mobile, entry.Mobile, v => user.Mobile = v),
            Mapped(dir.DepartmentAttribute, user.Department, entry.Department, v => user.Department = v),
        ];
    }

    /// <summary>
    /// Whether the user says already what the directory says: an ordinary sign-in then writes nothing and waits for nobody. An address that could not
    /// become the one of the account is tried again by the comparison.
    /// </summary>
    private static bool IsInStep(DirectoryConnection dir, DirectoryUser entry, User user)
        => user.DirectoryDisabledDate is null
           && user.Username == AccountNames.Normalize(entry.Login)
           && (AddressOf(dir, entry) is not { } address || address == user.Email || IsContactOf(user, address))
           && DetailsOf(dir, entry, user).All(d => d.Here == d.There);

    /// <summary>
    /// Takes over what the directory says, for one person at a time (see the class). What cannot be saved is written down and is no reason to refuse a
    /// sign-in or to end a comparison. The user of the caller, when the context tracks it, says afterwards what is stored.
    /// </summary>
    private async Task<PersonChange> KeepInStepAsync(DirectoryConnection dir, DirectoryUser entry, User user, CancellationToken cancel)
    {
        PersonChange change = await AtHomeAsync(user.TenantId, home => home.TakeOverAsync(dir, entry, user.Id, cancel));
        if (_db.Entry(user).State == EntityState.Unchanged)
        {
            await _db.Entry(user).ReloadAsync(cancel);
        }

        return change;
    }

    private async Task<PersonChange> TakeOverAsync(DirectoryConnection dir, DirectoryUser entry, long userId, CancellationToken cancel)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync(cancel);
        User? user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DirectoryId == dir.Id, cancel);
        if (user is null)
        {
            return new PersonChange();   // deleted meanwhile, or let go of the directory
        }

        bool letInAgain = user.DirectoryDisabledDate is not null;
        user.DirectoryDisabledDate = null;
        (bool updated, string? conflict) = await ApplyAsync(dir, entry, user, cancel);
        if (!updated && !letInAgain)
        {
            return new PersonChange(Conflict: conflict);
        }

        if (await SaveAsync(dir, user.AccountName, userId, cancel) is { } notSaved)
        {
            return new PersonChange(Conflict: notSaved);
        }

        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        _sessions.InvalidateUser(userId);
        if (letInAgain)
        {
            await _log.InfoAsync(ActivityCategory.Admin, $"User '{user.AccountName}' can sign in again: the directory '{dir.Name}' lets them in.", tenantId: user.TenantId, userId: userId);
        }

        return new PersonChange(updated, letInAgain, conflict);
    }

    /// <summary>
    /// Writes what the directory says into the user, under the lock of the names. A login or an address that somebody else has here stays theirs: the user
    /// keeps the username they had (the entry is found by its name in the directory), the address becomes the contact address. Returns whether anything
    /// changed, and that conflict.
    /// </summary>
    private async Task<(bool Changed, string? Conflict)> ApplyAsync(DirectoryConnection dir, DirectoryUser entry, User user, CancellationToken cancel)
    {
        Detail[] different = DetailsOf(dir, entry, user).Where(d => d.Here != d.There).ToArray();
        foreach (Detail detail in different)
        {
            detail.Take(detail.There);
        }

        string login = AccountNames.Normalize(entry.Login);
        bool renamed = login != user.Username;
        string? loginConflict = renamed ? await CheckLoginAsync(dir, login, user.Id, cancel) : null;
        if (renamed && loginConflict is null)
        {
            user.Username = login;
        }

        (bool moved, string? addressConflict) = await ApplyAddressAsync(dir, entry, user, cancel);
        return (different.Length > 0 || (renamed && loginConflict is null) || moved, loginConflict ?? addressConflict);
    }

    /// <summary>
    /// The address of the directory becomes the one of the account (not confirmed: the directory of a company proves nothing) when it is in a domain of the
    /// company, nobody else has it, and the person has no own mailbox with another one. Else it is the contact address.
    /// </summary>
    private async Task<(bool Changed, string? Conflict)> ApplyAddressAsync(DirectoryConnection dir, DirectoryUser entry, User user, CancellationToken cancel)
    {
        if (AddressOf(dir, entry) is not { } address)
        {
            return (false, null);
        }

        bool isContact = IsContactOf(user, address);
        if (address == user.Email)
        {
            user.ContactEmail = isContact ? null : user.ContactEmail;   // it says the same twice
            return (isContact, null);
        }

        string? conflict = null;
        if (await IsOurDomainAsync(dir, address, cancel) && !await HasOtherMailboxAsync(user, address, cancel))
        {
            conflict = await _names.CheckEmailAsync(address, user.Id == 0 ? null : user.Id, user.TenantId, cancel);
            if (conflict is null)
            {
                user.SetEmail(address, await _names.IsProvenByMailboxAsync(user.Id, address, cancel) ? DateTime.UtcNow : null);
                user.ContactEmail = isContact ? null : user.ContactEmail;
                return (true, null);
            }
        }

        if (isContact)
        {
            return (false, conflict);
        }

        user.ContactEmail = address;
        await DoubtOldAddressAsync(dir, user, cancel);
        return (true, conflict);
    }

    /// <summary>
    /// The directory gives somebody another address, and it could not become the one of the account: the old one signs them in as before, but the company
    /// may give it to somebody else now, so it proves nothing any more. An address outside the company is not the directory's business.
    /// </summary>
    private async Task DoubtOldAddressAsync(DirectoryConnection dir, User user, CancellationToken cancel)
    {
        if (user.DirectoryId is null || user.EmailConfirmedDate is null || user.Email is not { } old)
        {
            return;
        }

        if (await IsOurDomainAsync(dir, old, cancel) && !await _names.IsOwnMailboxAddressAsync(user.Id, user.TenantId, old, cancel))
        {
            user.SetEmail(old, null);
        }
    }

    /// <summary>Whether the person has an own mailbox at home that does not have this address: its address names them then, not the one of the directory.</summary>
    private async Task<bool> HasOtherMailboxAsync(User user, string address, CancellationToken cancel)
    {
        List<string> own = await _db.MailboxAliases.IgnoreQueryFilters()
            .Where(a => a.TenantId == user.TenantId && a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUserId == user.Id && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
            .Select(a => a.Address).ToListAsync(cancel);
        return own.Count > 0 && !own.Contains(address);
    }

    /// <summary>
    /// Compares the users of a directory with it: gone, disabled or no longer in the group = cannot sign in (and the open sessions end);
    /// back again = can; the rest is kept in step. A directory that cannot be reached changes nothing.
    /// </summary>
    public async Task<DirectorySyncResult> SyncAsync(DirectoryConnection dir, CancellationToken cancel = default)
    {
        List<User> users = await _db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.DirectoryId == dir.Id).OrderBy(u => u.Id).ToListAsync(cancel);
        int updated = 0, blocked = 0, unblocked = 0;
        var notes = new List<string>();
        try
        {
            foreach (User user in users)
            {
                cancel.ThrowIfCancellationRequested();
                DirectoryUser? entry = await ReadEntryAsync(dir, user, cancel);
                entry ??= (await _directories.FindUserAsync(dir, LoginOf(user), cancel)).User is { } found && !IsSomebodyElse(user.DirectoryUid, found) ? found : null;
                if (entry is not { Disabled: false })
                {
                    if (await BlockAsync(dir, user, cancel))
                    {
                        blocked++;
                        notes.Add($"{user.AccountName} cannot sign in any more.");
                    }

                    continue;
                }

                PersonChange change = await KeepInStepAsync(dir, entry, user, cancel);
                if (change.LetInAgain)
                {
                    unblocked++;
                    notes.Add($"{user.AccountName} can sign in again.");
                }

                if (change.Updated)
                {
                    updated++;
                }

                if (change.Conflict is not null)
                {
                    notes.Add($"{user.AccountName}: {change.Conflict}");
                }
            }

            dir.LastSyncDate = DateTime.UtcNow;
            dir.LastSyncOk = true;
            dir.LastSyncMessage = $"{users.Count} users compared: {updated} updated, {blocked} blocked, {unblocked} let in again.";
            await _db.SaveChangesAsync(cancel);
            return new DirectorySyncResult(true, dir.LastSyncMessage, users.Count, updated, blocked, unblocked, notes);
        }
        catch (DirectoryException ex)
        {
            // what was blocked or changed before the directory stopped answering stays as it is: nothing is guessed
            dir.LastSyncDate = DateTime.UtcNow;
            dir.LastSyncOk = false;
            dir.LastSyncMessage = "Not compared: " + ex.Message;
            await _db.SaveChangesAsync(cancel);
            return new DirectorySyncResult(false, dir.LastSyncMessage, users.Count, updated, blocked, unblocked, notes);
        }
    }

    /// <summary>The directory lets somebody in no longer. One transaction, and not through the tracked user: the row may belong to another tenant than the open one. Returns whether that is new.</summary>
    private async Task<bool> BlockAsync(DirectoryConnection dir, User user, CancellationToken cancel)
    {
        DateTime now = DateTime.UtcNow;
        await using (IDbContextTransaction transaction = await _db.Database.BeginTransactionAsync(cancel))
        {
            int blocked = await _db.Users.IgnoreQueryFilters()
                .Where(u => u.Id == user.Id && u.DirectoryId == dir.Id && u.DirectoryDisabledDate == null)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.DirectoryDisabledDate, now).SetProperty(u => u.UpdateDate, now), cancel);
            if (blocked == 0)
            {
                return false;
            }

            await EndSessionsAsync(user.Id, cancel);
            await transaction.CommitAsync(cancel);
        }

        Forget(user.Id);
        await _log.WarnAsync(ActivityCategory.Admin, $"User '{user.AccountName}' was blocked: the directory '{dir.Name}' has them gone, disabled or outside the group.", tenantId: user.TenantId, userId: user.Id);
        return true;
    }

    /// <summary>The sessions of a user that may not sign in any more end now, not when their cookie runs out, and their devices are told nothing any more. After the commit: <see cref="Forget"/>.</summary>
    private async Task EndSessionsAsync(long userId, CancellationToken cancel)
    {
        await _db.UserSessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(cancel);
        await _devices.EndAllAsync(userId, cancel);
        await _db.PushSubscriptions.Where(s => s.UserId == userId).ExecuteDeleteAsync(cancel);
    }

    private void Forget(long userId)
    {
        _sessions.InvalidateUser(userId);
        _cache.Forget(userId);
    }
}

/// <summary>Somebody who is here already.</summary>
/// <param name="ByAddress">A local user known by the address only, not by the login.</param>
/// <param name="SomebodyElse">A user of this directory with the login of the entry, but made from the entry of somebody who had the login before.</param>
public sealed record KnownPerson(long UserId, string Name, long? DirectoryId, bool ByAddress, bool SomebodyElse = false);

public sealed record DirectorySyncResult(bool Ok, string Message, int Users, int Updated, int Blocked, int UnblockedAgain, IReadOnlyList<string> Notes);
