using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace MatMail.Services;

/// <summary>Whom a typed name means.</summary>
/// <param name="MailboxCompanyId">The tenant of the person's own mailbox when its address was typed (it may be another one than their home), else null.</param>
public sealed record NameHit(User User, long? MailboxCompanyId);

/// <summary>An account an address could mean. <paramref name="Proven"/>: nobody else could have taken the address for them.</summary>
public sealed record NameMatch(long UserId, bool Proven);

/// <summary>A person of the open tenant, to be named to its administrator.</summary>
public sealed record PersonName(long Id, string Name);

/// <summary>
/// The only place that knows which name belongs to whom: a person signs in with the address of the account (<see cref="User.Email"/>), with the
/// username or with the address of an own mailbox, and nobody may take or hide a name of somebody else. Everything that writes one of them does
/// it in a transaction that starts with <see cref="BeginAsync"/>, checks after that, and checks only a value that differs from the stored one: a
/// domain somebody else registers later must not keep a person from saving their phone number.
/// <para>
/// <b>Proven</b> is a confirmed address of the account, the address of an own mailbox at home in a confirmed domain, and a username without "@".
/// The rest signs in all the same, but it is only what somebody typed: no invitation, no link with MatIdentity and no right goes by it.
/// </para>
/// </summary>
public sealed class AccountNames(MatMailDbContext db)
{
    public const string EmailInvalid = "The e-mail address is not valid.";

    /// <summary>One sentence for every reason: it must not tell whether somebody has the address, or where.</summary>
    public const string EmailTaken = "This e-mail address is taken or belongs to another company.";

    public const string UsernameTaken = "This username is already in use.";
    public const string UsernameInvalid = "A username has only letters, digits, dots, dashes and underscores.";
    public const string AddressSignsIn = "Somebody signs in with this address.";
    public const string TextTooLong = "The text is too long.";

    private const int MaxLength = 320;

    /// <summary>The form names are stored and compared in: without blanks around, lower case.</summary>
    public static string Normalize(string? typed) => (typed ?? string.Empty).Trim().ToLowerInvariant();

    // ---- writing a name --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the transaction a name is written in and takes the lock. Null: a transaction is open already, it holds the lock from now on and
    /// whoever opened it commits.
    /// </summary>
    public async Task<IDbContextTransaction?> BeginAsync(CancellationToken cancel = default)
    {
        IDbContextTransaction? own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancel) : null;
        try
        {
            await LockAsync(cancel);
            return own;
        }
        catch when (own is not null)
        {
            await own.DisposeAsync();   // left open, the next writer would join it and nobody would commit
            throw;
        }
    }

    /// <summary>
    /// One writer of names at a time, until the transaction ends. The address of a mailbox and the names of a person are in different tables, so
    /// no unique index keeps two requests from giving the same address to two people: each would check before the other one has written.
    /// </summary>
    public async Task LockAsync(CancellationToken cancel = default)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The lock of the account names needs an open transaction");
        }

        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('matmail.account-names'))", cancel);
    }

    /// <summary>
    /// Saves what was changed. A name that somebody else has all the same (a writer without the lock), or a text longer than its column, is a refusal
    /// with the usual sentence instead of an error; the changes are forgotten then, so that the next save does not try them again.
    /// </summary>
    public async Task<string?> SaveAsync(CancellationToken cancel = default)
    {
        try
        {
            await db.SaveChangesAsync(cancel);
            return null;
        }
        catch (DbUpdateException ex) when (RefusalOf(ex) is { } refusal)
        {
            db.ChangeTracker.Clear();
            return refusal;
        }
    }

    /// <summary>What somebody typed as the one name of a new account: an address becomes the address of the account, anything else the username.</summary>
    public static (string? Email, string? Username) Split(string? typed)
        => Normalize(typed) is not { Length: > 0 } name ? (null, null) : name.Contains('@') ? (name, null) : (null, name);

    private static string? RefusalOf(DbUpdateException ex)
        => ex.InnerException switch
        {
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_User_Email" } => EmailTaken,
            PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_User_Username" } => UsernameTaken,
            PostgresException { SqlState: PostgresErrorCodes.StringDataRightTruncation } => TextTooLong,
            _ => null,
        };

    // ---- finding a person ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The person a typed name means, in every tenant: by the address of the account, by the username, by the address of an own mailbox (mail
    /// programs offer it as the user name). A directory is asked after this, by the sign-in. The user is tracked.
    /// <para>
    /// The password of somebody of a directory goes to a server of their company. So an address that is only written down for them means them only
    /// while nothing says that it is somebody else's (<see cref="MayMeanAsync"/>), and a username not on the page of a company they have nothing to do
    /// with (<see cref="IsForAsync"/>); else a company could collect the passwords of another one.
    /// </para>
    /// </summary>
    /// <param name="companyId">The tenant whose sign-in page it is; null: the page of the installation, IMAP or SMTP.</param>
    public async Task<NameHit?> FindAsync(string? typed, long? companyId = null, CancellationToken cancel = default)
    {
        string name = Normalize(typed);
        if (name.Length == 0)
        {
            return null;
        }

        List<User> named = await db.Users.IgnoreQueryFilters()   // two at most: both names are unique
            .Where(u => u.Email == name || u.Username == name)
            .OrderBy(u => u.Email == name ? 0 : 1)
            .ToListAsync(cancel);
        if (!name.Contains('@') || MailAddresses.IsCatchAll(name))
        {
            return named.Count > 0 && await IsForAsync(named[0], companyId, cancel) ? new NameHit(named[0], null) : null;
        }

        var mailbox = await db.MailboxAliases.IgnoreQueryFilters()
            .Where(a => a.Address == name && a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUserId != null)
            .Select(a => new { Owner = a.Mailbox!.OwnerUser!, a.Mailbox.TenantId })
            .FirstOrDefaultAsync(cancel);
        string domain = MailAddresses.DomainOf(name);
        long? domainOf = await db.Domains.IgnoreQueryFilters().Where(d => d.Name == domain && d.VerifiedDate != null).Select(d => (long?)d.TenantId).FirstOrDefaultAsync(cancel);
        long? provenOwner = mailbox is not null && mailbox.TenantId == domainOf && mailbox.TenantId == mailbox.Owner.TenantId ? mailbox.Owner.Id : null;
        foreach (User user in named)
        {
            bool confirmed = user.Email == name && user.EmailConfirmedDate is not null;
            if (confirmed || user.DirectoryId is null || ((provenOwner ?? user.Id) == user.Id && await MayMeanAsync(user, name, user.TenantId, domainOf, companyId, cancel)))
            {
                return new NameHit(user, mailbox?.Owner.Id == user.Id ? mailbox.TenantId : null);
            }
        }

        return mailbox is not null && (mailbox.Owner.DirectoryId is null || await MayMeanAsync(mailbox.Owner, name, mailbox.TenantId, domainOf, companyId, cancel))
            ? new NameHit(mailbox.Owner, mailbox.TenantId)
            : null;
    }

    /// <summary>
    /// Whether the sign-in page of a tenant is for somebody: for its own people and guests. A password that is checked here goes nowhere, so whoever has
    /// one signs in on every page.
    /// </summary>
    private async Task<bool> IsForAsync(User user, long? companyId, CancellationToken cancel)
        => companyId is null || companyId == user.TenantId || user.DirectoryId is null
           || await db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == companyId && m.UserId == user.Id, cancel);

    /// <summary>
    /// Whether an address nobody has confirmed may mean somebody of a directory. The tenant the domain is confirmed for says whose address it is. When that is
    /// another one, or none, the page of a tenant is for its own people and guests, and nobody of the other one may have a password by this name: a directory of
    /// its own, a mailbox or a contact address with it. Without all that it is a login name of before the domain was confirmed, and goes on working.
    /// </summary>
    /// <param name="givenBy">The tenant that has given them the address: their home, or the one their mailbox is in.</param>
    /// <param name="domainOf">The tenant the domain of the address is confirmed for.</param>
    /// <param name="companyId">The tenant whose sign-in page it is.</param>
    private async Task<bool> MayMeanAsync(User user, string name, long givenBy, long? domainOf, long? companyId, CancellationToken cancel)
    {
        if (domainOf == givenBy)
        {
            return true;
        }

        if (!await IsForAsync(user, companyId, cancel))
        {
            return false;
        }

        return domainOf is null || !await db.Tenants.IgnoreQueryFilters().AnyAsync(
            t => t.Id == domainOf && (db.DirectoryConnections.IgnoreQueryFilters().Any(d => d.TenantId == t.Id && d.IsActive)
                || db.MailboxAliases.IgnoreQueryFilters().Any(a => a.TenantId == t.Id && a.Address == name)
                || db.Users.IgnoreQueryFilters().Any(u => u.TenantId == t.Id && u.ContactEmail != null && u.ContactEmail.Trim().ToLower() == name)),
            cancel);
    }

    /// <summary>
    /// Every account an address could mean, for somebody MatIdentity vouches for. An own mailbox counts only at home and in a confirmed domain:
    /// anybody could have registered another one.
    /// </summary>
    public async Task<IReadOnlyList<NameMatch>> FindAllByAddressAsync(string address, CancellationToken cancel = default)
    {
        string name = Normalize(address);
        if (!name.Contains('@'))
        {
            return [];
        }

        List<NameMatch> matches = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Email == name || u.Username == name)
            .Select(u => new NameMatch(u.Id, u.Email == name && u.EmailConfirmedDate != null))
            .ToListAsync(cancel);
        List<long> owners = await ProvenMailboxAddresses().Where(a => a.Address == name).Select(a => a.Mailbox!.OwnerUserId!.Value).ToListAsync(cancel);
        return matches.Concat(owners.Select(owner => new NameMatch(owner, true)))
            .GroupBy(m => m.UserId)
            .Select(same => new NameMatch(same.Key, same.Any(m => m.Proven)))
            .ToList();
    }

    /// <summary>The one account a typed name proves (see above); null: nobody, or it does not say who. For everything that hands somebody a right.</summary>
    public async Task<long?> FindProvenAsync(string? typed, CancellationToken cancel = default)
    {
        string name = Normalize(typed);
        if (!name.Contains('@'))
        {
            return await db.Users.IgnoreQueryFilters().Where(u => u.Username == name).Select(u => (long?)u.Id).FirstOrDefaultAsync(cancel);
        }

        List<long> proven = (await FindAllByAddressAsync(name, cancel)).Where(m => m.Proven).Select(m => m.UserId).ToList();
        return proven.Count == 1 ? proven[0] : null;
    }

    /// <summary>The names of a person that prove who they are.</summary>
    public async Task<IReadOnlyList<string>> ProvenNamesAsync(User user, CancellationToken cancel = default)
    {
        List<string> names = await ProvenMailboxAddresses().Where(a => a.Mailbox!.OwnerUserId == user.Id).Select(a => a.Address).ToListAsync(cancel);
        if (user.Email is not null && user.EmailConfirmedDate is not null)
        {
            names.Add(user.Email);
        }

        if (user.Username is not null && !user.Username.Contains('@'))
        {
            names.Add(user.Username);
        }

        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Whether an address is the person's own by their mailbox at home, in a confirmed domain.</summary>
    public Task<bool> IsProvenByMailboxAsync(long userId, string address, CancellationToken cancel = default)
    {
        string name = Normalize(address);
        return ProvenMailboxAddresses().AnyAsync(a => a.Address == name && a.Mailbox!.OwnerUserId == userId, cancel);
    }

    /// <summary>The addresses of personal mailboxes at the home of their owner whose domain is confirmed for that tenant.</summary>
    internal IQueryable<MailboxAlias> ProvenMailboxAddresses()
        => db.MailboxAliases.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUser!.TenantId == a.Mailbox.TenantId && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
            .Where(a => db.Domains.Any(d => d.TenantId == a.Mailbox!.TenantId && d.VerifiedDate != null && a.Address.EndsWith("@" + d.Name)));

    // ---- may somebody have this name? ------------------------------------------------------------------------------------------------------

    /// <summary>Whether an account may have this address. Returns what is wrong (a key) or null.</summary>
    /// <param name="userId">Whose account it is; null: a new one.</param>
    /// <param name="homeTenantId">The tenant the account belongs to.</param>
    public async Task<string?> CheckEmailAsync(string email, long? userId, long homeTenantId, CancellationToken cancel = default)
    {
        string address = Normalize(email);

        // "mailto:" and angle brackets are taken off for a check of the form only: what is stored has to be the plain address.
        if (address != MailAddresses.Normalize(address) || !MailAddresses.IsValid(address) || MailAddresses.IsCatchAll(address))
        {
            return EmailInvalid;
        }

        return await BelongsToSomebodyElseAsync(address, userId, homeTenantId, cancel) ? EmailTaken : null;
    }

    /// <summary>Whether an account may have this username. Returns what is wrong (a key) or null.</summary>
    /// <param name="userId">Whose account it is; null: a new one.</param>
    /// <param name="directoryTenantId">
    /// The tenant of the directory that gives the name as its login; null: somebody typed it. A directory decides itself how its logins look; one that
    /// is an address is checked like an address too, or it would hide the owner of a mailbox.
    /// </param>
    public async Task<string?> CheckUsernameAsync(string username, long? userId, long? directoryTenantId = null, CancellationToken cancel = default)
    {
        string name = Normalize(username);
        if (name.Length is 0 or > MaxLength || (directoryTenantId is null && !name.All(IsPlain)))
        {
            return UsernameInvalid;
        }

        bool taken = directoryTenantId is long home && name.Contains('@')
            ? await BelongsToSomebodyElseAsync(name, userId, home, cancel)
            : await SignsInSomebodyElseAsync(name, userId, cancel);
        return taken ? UsernameTaken : null;
    }

    private static bool IsPlain(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_';

    /// <summary>
    /// Whether a mailbox may have this address: not while anybody but its owner signs in with it. Returns what is wrong (a key) or null. Who it is may
    /// be told to an administrator of the person's own tenant only: <see cref="HolderHereAsync"/>.
    /// </summary>
    /// <param name="ownerUserId">The owner of the personal mailbox; null: a shared one or one without an owner.</param>
    public async Task<string?> CheckMailboxAddressAsync(string address, long? ownerUserId, CancellationToken cancel = default)
        => await SignsInSomebodyElseAsync(Normalize(address), ownerUserId, cancel) ? AddressSignsIn : null;

    /// <summary>The person of the open tenant who signs in with this address; null: nobody, or somebody of another tenant.</summary>
    public async Task<PersonName?> HolderHereAsync(string address, CancellationToken cancel = default)
    {
        string name = Normalize(address);
        return db.CurrentTenantId is not long here
            ? null
            : await db.Users.AsNoTracking()
                .Where(u => u.TenantId == here && (u.Email == name || u.Username == name))
                .Select(u => new PersonName(u.Id, u.DisplayName))
                .FirstOrDefaultAsync(cancel);
    }

    /// <summary>Whether the address is one of the person's own personal mailbox at home.</summary>
    public Task<bool> IsOwnMailboxAddressAsync(long userId, long homeTenantId, string address, CancellationToken cancel = default)
    {
        string name = Normalize(address);
        return db.MailboxAliases.IgnoreQueryFilters().AnyAsync(
            a => a.Address == name && a.Mailbox!.TenantId == homeTenantId && a.Mailbox.Type == MailboxType.Personal && a.Mailbox.OwnerUserId == userId, cancel);
    }

    /// <summary>Whether anybody signs in with a username: the sign-in page mentions it only then.</summary>
    public async Task<bool> UsernamesInUseAsync(CancellationToken cancel = default)
        => await db.Users.IgnoreQueryFilters().AnyAsync(u => u.IsActive && u.Email == null, cancel)
           || await db.DirectoryConnections.IgnoreQueryFilters().AnyAsync(d => d.IsActive, cancel);

    private Task<bool> SignsInSomebodyElseAsync(string name, long? userId, CancellationToken cancel)
        => db.Users.IgnoreQueryFilters().AnyAsync(u => (u.Email == name || u.Username == name) && (userId == null || u.Id != userId), cancel);

    /// <summary>
    /// Whether an address is not free for this account: somebody else signs in with it, it leads to a mailbox of the home tenant that is not the
    /// person's own (one without an owner is free), or its domain is confirmed for another tenant – that covers the mailboxes there. What another
    /// tenant has registered without a confirmation does not count: otherwise anybody could keep people from using their own address.
    /// </summary>
    private async Task<bool> BelongsToSomebodyElseAsync(string address, long? userId, long homeTenantId, CancellationToken cancel)
    {
        string domain = MailAddresses.DomainOf(address);
        return await SignsInSomebodyElseAsync(address, userId, cancel)
               || await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == domain && d.TenantId != homeTenantId && d.VerifiedDate != null, cancel)
               || await db.MailboxAliases.IgnoreQueryFilters().AnyAsync(
                   a => a.Address == address && a.Mailbox!.TenantId == homeTenantId
                        && !(a.Mailbox.Type == MailboxType.Personal && (a.Mailbox.OwnerUserId == null || a.Mailbox.OwnerUserId == userId)), cancel);
    }
}
