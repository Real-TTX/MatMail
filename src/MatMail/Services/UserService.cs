using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>What the user form edits.</summary>
public sealed class UserInput
{
    /// <summary>The address the person signs in with and is known by. Empty: the address of the mailbox, else an account that has a username only.</summary>
    public string? Email { get; set; }

    /// <summary>The optional second name to sign in with.</summary>
    public string? Username { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The contact address from before the account address; nobody signs in with it.</summary>
    public string? ContactEmail { get; set; }
    public string? JobTitle { get; set; }
    public string? Phone { get; set; }
    public string? Salutation { get; set; }
    public string? Title { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Department { get; set; }
    public string? Mobile { get; set; }
    public string? Fax { get; set; }

    /// <summary>Required for new users; for existing users only set when the password is to change.</summary>
    public string? Password { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsSystemAdmin { get; set; }
    public bool MustChangePassword { get; set; }
    public long[] RoleIds { get; set; } = Array.Empty<long>();

    /// <summary>New users only: create a personal mailbox.</summary>
    public bool CreateMailbox { get; set; } = true;

    /// <summary>New users only: the address of the mailbox; empty = <see cref="Email"/>.</summary>
    public string? PrimaryAddress { get; set; }

    /// <summary>New users only: the mailbox without an owner that has the address (<see cref="UserService.WaitingMailboxAsync"/>), when somebody said that the person gets it.</summary>
    public long? TakeMailboxId { get; set; }

    /// <summary>New users only: whoever sets up the installation says who they are, there is nobody else to take the address away from.</summary>
    internal bool EmailIsConfirmed { get; set; }
}

/// <summary>A personal mailbox that has no owner any more, for the question whether a new person gets it.</summary>
/// <param name="People">Who else has access to it, and keeps it.</param>
public sealed record WaitingMailbox(long Id, string Name, int Messages, IReadOnlyList<string> People);

/// <summary>
/// Business functions around users: create, update, password, delete. Errors come back as English source strings. Everything is checked before
/// anything is written, and written in one transaction: an error leaves nothing behind.
/// </summary>
public sealed class UserService
{
    /// <summary>What the column of a name takes, of a person and of a mailbox; the forms stop there.</summary>
    public const int NameLength = 200;

    /// <summary>What a person is told who tries to set the password of somebody a directory (Active Directory, LDAP) signs in.</summary>
    public const string DirectoryPasswordMessage = "The password is managed in the directory.";

    public const string DirectoryUsername = "The username comes from the directory.";
    public const string OnlyPlatform = "Only platform administrators can do this.";
    public const string NoSuchPerson = "The person does not exist.";
    public const string EmailMissing = "Enter an e-mail address.";
    public const string NameMissing = "Name is required.";
    public const string NameTooLong = "The name is too long.";
    public const string OwnRole = "Only somebody else can take this role away from you.";
    public const string MoreRights = "Only somebody with the same rights can change this person.";
    public const string ContactInvalid = "The contact address is not valid.";
    public const string MailboxWaits = "There is a mailbox without an owner with this address.";
    public const string MailboxWaitsForSomebody = "A mailbox without an owner has this address. Ask somebody who manages the mailboxes.";
    private const string LastPlatformAdministrator = "There must be at least one active platform administrator.";

    private readonly MatMailDbContext _db;
    private readonly CurrentUser _current;
    private readonly AccountNames _names;
    private readonly SignInService _signIn;
    private readonly MailboxService _mailboxes;
    private readonly SessionCache _cache;
    private readonly ActivityLogger _log;
    private readonly AppDeviceRevocation _devices;
    private readonly MatAccess? _access;

    /// <param name="access">What MatPlatform remembers of people of MatIdentity; not there outside the web application.</param>
    public UserService(
        MatMailDbContext db, CurrentUser current, AccountNames names, SignInService signIn, MailboxService mailboxes, SessionCache cache, ActivityLogger log, AppDeviceRevocation devices, MatAccess? access = null)
    {
        _db = db;
        _current = current;
        _names = names;
        _signIn = signIn;
        _mailboxes = mailboxes;
        _cache = cache;
        _log = log;
        _devices = devices;
        _access = access;
    }

    /// <summary>The property of <see cref="UserInput"/> an error belongs to, so that a page can show it at its field; null: none of them.</summary>
    public static string? FieldOf(string? error) => error switch
    {
        NameMissing or NameTooLong => nameof(UserInput.DisplayName),
        EmailMissing or AccountNames.EmailInvalid or AccountNames.EmailTaken => nameof(UserInput.Email),
        AccountNames.UsernameTaken or AccountNames.UsernameInvalid or DirectoryUsername => nameof(UserInput.Username),
        ContactInvalid => nameof(UserInput.ContactEmail),
        SignInService.PasswordTooShortMessage or DirectoryPasswordMessage or ExternalSignInService.PasswordFirst => nameof(UserInput.Password),
        MailboxService.NoDomainYet or MailboxService.NotOurDomain or MailboxService.ForeignDomain or MailboxService.AddressTaken or MailboxService.HasMailbox
            or AccountNames.AddressSignsIn or MailboxWaits or MailboxWaitsForSomebody => nameof(UserInput.PrimaryAddress),
        _ => null,
    };

    /// <summary>A user of any tenant by id, or null. Not tracked.</summary>
    public Task<User?> FindAsync(long id, CancellationToken cancel = default)
        => _db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancel);

    /// <summary>Whether somebody of the open tenant works in other tenants as well: deleting them ends that, too.</summary>
    public async Task<bool> HasOtherCompaniesAsync(long id, CancellationToken cancel = default)
        => await _db.Users.AnyAsync(u => u.Id == id, cancel)
           && await _db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.UserId == id, cancel);

    // ---- a new person ----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The personal mailbox of the open tenant that has this address and no owner (somebody left, somebody follows). A new person with the address
    /// gets it, never silently: <see cref="CreateAsync"/> refuses until <see cref="UserInput.TakeMailboxId"/> names it. Only for somebody who manages
    /// the mailboxes: nobody else learns what is in it and who has access.
    /// </summary>
    public Task<WaitingMailbox?> WaitingMailboxAsync(string address, CancellationToken cancel = default)
        => _current.TenantId is long tenant && _current.Can(Permissions.MailboxesManage)
            ? WaitingMailboxAsync(address, tenant, cancel)
            : Task.FromResult<WaitingMailbox?>(null);

    private async Task<WaitingMailbox?> WaitingMailboxAsync(string address, long tenantId, CancellationToken cancel = default)
    {
        string normalized = MailAddresses.Normalize(address);
        var mailbox = await _db.MailboxAliases.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.Address == normalized && a.TenantId == tenantId && a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUserId == null)
            .Select(a => new { a.Mailbox!.Id, a.Mailbox.Name })
            .FirstOrDefaultAsync(cancel);
        if (mailbox is null)
        {
            return null;
        }

        // Without the filter: people of other tenants who work here may have access as well.
        List<string> people = await _db.MailboxPermissions.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.MailboxId == mailbox.Id).OrderBy(p => p.User!.DisplayName).Select(p => p.User!.DisplayName).ToListAsync(cancel);
        int messages = await _db.MailMessages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox.Id, cancel);
        return new WaitingMailbox(mailbox.Id, mailbox.Name, messages, people);
    }

    /// <summary>
    /// Adds a person, with a mailbox when it is wanted. Inside a transaction of the caller it only joins: the caller commits, and writes to the log
    /// what is worth it.
    /// </summary>
    public async Task<(User? User, string? Error)> CreateAsync(UserInput input, long? tenantId = null)
    {
        long tenant = tenantId ?? _current.TenantId ?? throw new InvalidOperationException("No tenant to create the user in");
        await using IDbContextTransaction? own = await _names.BeginAsync();

        string? address = input.CreateMailbox ? NameOrNull(input.PrimaryAddress) ?? NameOrNull(input.Email) : null;
        string? email = NameOrNull(input.Email) ?? address;
        string? username = NameOrNull(input.Username);
        WaitingMailbox? waiting = address is null ? null : await WaitingMailboxAsync(address, tenant);

        string? error = email is null && username is null ? EmailMissing : ValidateProfile(input, null) ?? SignInService.ValidatePasswordStrength(input.Password);
        error ??= input.IsSystemAdmin && !_current.IsSystemAdmin ? OnlyPlatform : null;
        error ??= email is null ? null : await _names.CheckEmailAsync(email, null, tenant);
        error ??= username is null ? null : await _names.CheckUsernameAsync(username, null);
        error ??= address is null ? null : await CheckMailboxAsync(address, waiting, input.TakeMailboxId, tenant);
        if (error is not null)
        {
            return (null, error);
        }

        var user = new User { TenantId = tenant, Username = username, IsActive = input.IsActive, IsSystemAdmin = input.IsSystemAdmin, MustChangePassword = input.MustChangePassword };
        user.SetEmail(email, input.EmailIsConfirmed ? DateTime.UtcNow : null);
        ApplyProfile(user, input);
        user.PasswordHash = _signIn.HashPassword(user, input.Password!);
        _db.Users.Add(user);
        error = await _names.SaveAsync();
        if (error is not null)
        {
            return (null, error);
        }

        await SetRolesAsync(user, input.RoleIds);
        (OwnerChange? handedOver, error) = await GiveMailboxAsync(user, input.CreateMailbox, address, waiting);
        if (error is not null)
        {
            _db.ChangeTracker.Clear();   // rolled back: a later save must not try it again
            return (null, error);
        }

        if (email is not null && user.EmailConfirmedDate is null && await _names.IsProvenByMailboxAsync(user.Id, email))
        {
            user.SetEmail(email, DateTime.UtcNow);
            await _db.SaveChangesAsync();
        }

        if (own is null)
        {
            return (user, null);
        }

        await own.CommitAsync();
        await LogAsync($"The person '{user.DisplayName}' was added.", tenant);
        if (handedOver is not null)
        {
            await LogAsync($"'{user.DisplayName}' got the mailbox '{waiting!.Name}', which had no owner.", tenant);
            await _mailboxes.TellAsync(handedOver);
        }

        return (user, null);
    }

    private async Task<string?> CheckMailboxAsync(string address, WaitingMailbox? waiting, long? takeMailboxId, long tenantId)
    {
        if (waiting is null)
        {
            return await _mailboxes.CheckAddressAsync(address, tenantId, ownerUserId: null);
        }

        return !_current.Can(Permissions.MailboxesManage) ? MailboxWaitsForSomebody
            : waiting.Id != takeMailboxId ? MailboxWaits
            : null;
    }

    private async Task<(OwnerChange? HandedOver, string? Error)> GiveMailboxAsync(User user, bool wanted, string? address, WaitingMailbox? waiting)
    {
        if (waiting is not null)
        {
            return await _mailboxes.HandOverAsync(waiting.Id, user.Id);
        }

        if (!wanted)
        {
            return (null, null);
        }

        Mailbox mailbox = await _mailboxes.CreateMailboxAsync(user.DisplayName, MailboxType.Personal, user.Id, user.TenantId);
        return (null, address is null ? null : await _mailboxes.AddAddressAsync(mailbox, address, isPrimary: true));
    }

    // ---- changing a person -----------------------------------------------------------------------------------------------------------------

    /// <param name="keepSession">The session of the person who makes the change: it stays valid when they change their own password.</param>
    public async Task<string?> UpdateAsync(long id, UserInput input, Guid? keepSession = null)
    {
        await using IDbContextTransaction? own = await _names.BeginAsync();
        User? user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return NoSuchPerson;
        }

        bool inDirectory = user.DirectoryId is not null;
        bool passwordChanged = !string.IsNullOrEmpty(input.Password);
        (string? Email, string? Username) before = (user.Email, user.Username);
        (string? Email, string? Username) after = (NameOrNull(input.Email), NameOrNull(input.Username));
        if (after.Username == after.Email && !inDirectory)
        {
            after.Username = null;   // the own address is no second name
        }

        string? error = await CheckRightsAsync(user, input) ?? ValidateProfile(input, user);
        error ??= after.Email is null && after.Username is null ? EmailMissing : null;
        error ??= !passwordChanged ? null
            // The password of somebody who signs in through a directory is the directory's: a hash set here would never be asked for.
            : inDirectory ? DirectoryPasswordMessage
            : SignInService.ValidatePasswordStrength(input.Password);
        error ??= input.MustChangePassword && !inDirectory && !passwordChanged && !user.HasPassword ? ExternalSignInService.PasswordFirst : null;   // they could not change what they do not have
        error ??= await CheckChangedNamesAsync(user, after.Email, after.Username);
        if (error is not null)
        {
            return error;
        }

        if (after.Email != before.Email)
        {
            // Typed by an administrator, so it proves nothing – unless the address is the person's own by their mailbox.
            bool proven = after.Email is not null && await _names.IsProvenByMailboxAsync(id, after.Email);
            user.SetEmail(after.Email, proven ? DateTime.UtcNow : null);
            user.PendingEmail = null;   // a link to another address that is still open would not be taken any more
        }

        bool switched = user.IsActive != input.IsActive;
        user.Username = after.Username;
        ApplyProfile(user, input);
        user.IsActive = input.IsActive;
        user.IsSystemAdmin = input.IsSystemAdmin;
        user.MustChangePassword = input.MustChangePassword && !inDirectory;
        if (passwordChanged)
        {
            user.PasswordHash = _signIn.HashPassword(user, input.Password!);
            user.FailedLoginCount = 0;
            user.LockedUntilDate = null;
            user.DirectoryDisabledDate = null;   // the directory that locked them out is gone: whoever gets a password of their own comes in with it
        }

        error = await _names.SaveAsync();
        if (error is not null)
        {
            return error;
        }

        bool rolesChanged = await SetRolesAsync(user, input.RoleIds);

        // A deactivated user and a new password end the sessions that were signed in before (a stolen session must not survive a reset).
        if (!input.IsActive || passwordChanged)
        {
            await EndSessionsAsync(id, input.IsActive ? keepSession : null);
        }

        if (own is not null)
        {
            await own.CommitAsync();
        }

        _cache.InvalidateUser(id);
        await LogChangesAsync(user, before, passwordChanged);
        if (rolesChanged)
        {
            await LogAsync($"The roles of '{user.DisplayName}' were changed.", user.TenantId);
        }

        if (switched)
        {
            await LogAsync($"The account of '{user.DisplayName}' was switched {(user.IsActive ? "on" : "off")}.", user.TenantId);
        }

        return null;
    }

    /// <summary>Whoever may manage the users of a tenant must not be able to take over the installation by editing a platform administrator, nor lock themselves out.</summary>
    private async Task<string?> CheckRightsAsync(User user, UserInput input)
    {
        if (!_current.IsSystemAdmin && (user.IsSystemAdmin || input.IsSystemAdmin))
        {
            return OnlyPlatform;
        }

        if (_current.UserId == user.Id && !input.IsActive)
        {
            return "You cannot deactivate your own account.";
        }

        if (_current.UserId == user.Id && await GivesUpPeopleAsync(user, input.RoleIds))
        {
            return OwnRole;
        }

        if (await HasMoreRightsAsync(_db, _current, user.Id, user.TenantId))
        {
            return MoreRights;
        }

        bool stops = user.IsSystemAdmin && (!input.IsSystemAdmin || (user.IsActive && !input.IsActive));
        return stops && !await OtherPlatformAdministratorAsync(user.Id) ? LastPlatformAdministrator : null;
    }

    /// <summary>Whether somebody would no longer manage the people after this: they could not take it back, and perhaps nobody else is there who can.</summary>
    private async Task<bool> GivesUpPeopleAsync(User user, long[] roleIds)
    {
        if (_current.IsSystemAdmin || !_current.Can(Permissions.UsersManage))
        {
            return false;
        }

        List<Role> roles = (await _db.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => r.TenantId == user.TenantId).ToListAsync())
            .FindAll(r => r.Permissions.Contains(Permissions.UsersManage));
        long[] held = await _db.UserRoles.Where(ur => ur.UserId == user.Id).Select(ur => ur.RoleId).ToArrayAsync();
        return roles.Exists(r => held.Contains(r.Id)) && !roles.Exists(r => (r.Permissions.All(_current.Can) ? roleIds : held).Contains(r.Id));
    }

    /// <summary>
    /// Whether somebody administers more in the tenant than the acting person. Their account is not up to the acting person then: a new password for an
    /// administrator would be the way to rights that nobody without them may hand out. Mail alone does not count, whoever manages people may have none.
    /// </summary>
    public static async Task<bool> HasMoreRightsAsync(MatMailDbContext db, CurrentUser current, long userId, long tenantId, CancellationToken cancel = default)
        => !current.IsSystemAdmin && (await db.UserRoles.IgnoreQueryFilters().Where(ur => ur.UserId == userId && ur.Role!.TenantId == tenantId)
            .Select(ur => ur.Role!.Permissions).ToListAsync(cancel)).Exists(held => !held.All(p => p == Permissions.MailUse || current.Can(p)));

    /// <summary>The same about somebody at home in the open tenant, for the page.</summary>
    public Task<bool> HasMoreRightsAsync(User user, CancellationToken cancel) => HasMoreRightsAsync(_db, _current, user.Id, user.TenantId, cancel);

    private Task<bool> OtherPlatformAdministratorAsync(long userId)
        => _db.Users.IgnoreQueryFilters().AnyAsync(u => u.IsSystemAdmin && u.IsActive && u.DirectoryDisabledDate == null && u.Id != userId);

    /// <summary>Only names that changed: a domain another tenant registers later must not keep anybody from changing a phone number.</summary>
    private async Task<string?> CheckChangedNamesAsync(User user, string? email, string? username)
    {
        if (username != user.Username && user.DirectoryId is not null)
        {
            return DirectoryUsername;
        }

        string? error = email is null || email == user.Email ? null : await _names.CheckEmailAsync(email, user.Id, user.TenantId);
        return error ?? (username is null || username == user.Username ? null : await _names.CheckUsernameAsync(username, user.Id));
    }

    private async Task LogChangesAsync(User user, (string? Email, string? Username) before, bool passwordChanged)
    {
        await LogAsync($"The person '{user.DisplayName}' was changed.", user.TenantId);
        foreach ((string? old, string? now) in new[] { (before.Email, user.Email), (before.Username, user.Username) })
        {
            if (old != now)
            {
                await LogAsync($"The sign-in name of '{user.DisplayName}' was changed from {old ?? "–"} to {now ?? "–"}.", user.TenantId);
            }
        }

        if (passwordChanged)
        {
            await LogAsync($"The password of '{user.DisplayName}' was set.", user.TenantId);
        }
    }

    /// <summary>Sets a new password for the user and ends all of their other sessions, both or neither: whoever has a stolen one must not keep it.</summary>
    public async Task<string?> ChangePasswordAsync(long userId, string newPassword, Guid? keepSession = null)
    {
        string? error = SignInService.ValidatePasswordStrength(newPassword);
        if (error is not null)
        {
            return error;
        }

        User? user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null)
        {
            return NoSuchPerson;
        }

        if (user.DirectoryId is not null)
        {
            return DirectoryPasswordMessage;
        }

        await using IDbContextTransaction transaction = await _db.Database.BeginTransactionAsync();
        user.PasswordHash = _signIn.HashPassword(user, newPassword);
        user.MustChangePassword = false;
        await _db.SaveChangesAsync();

        await EndSessionsAsync(userId, keepSession);
        await transaction.CommitAsync();
        _cache.InvalidateUser(userId);
        await _log.InfoAsync(ActivityCategory.Auth, $"'{user.AccountName}' changed the password.", tenantId: user.TenantId, userId: userId);
        return null;
    }

    /// <summary>
    /// Ends the sessions of a person except one that may stay. When all of them end, their devices get no notifications any more either: a lost
    /// phone must not go on showing who writes.
    /// </summary>
    private async Task EndSessionsAsync(long userId, Guid? keepSession)
    {
        await _db.UserSessions.Where(s => s.UserId == userId && (keepSession == null || s.Token != keepSession)).ExecuteDeleteAsync();
        await _devices.EndAllAsync(userId);
        if (keepSession is null)
        {
            await _db.PushSubscriptions.Where(s => s.UserId == userId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// Deletes a user. The personal mailbox is deleted with them or kept as an owner-less mailbox; what forwards mail out of it is switched off, and so
    /// is what they made in other mailboxes.
    /// </summary>
    public async Task<string?> DeleteAsync(long id, bool deleteMailbox)
    {
        if (_current.UserId == id)
        {
            return "You cannot delete your own account.";
        }

        await using IDbContextTransaction? own = await _names.BeginAsync();
        User? user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return NoSuchPerson;
        }

        if (user.IsSystemAdmin && !_current.IsSystemAdmin)
        {
            return OnlyPlatform;
        }

        if (user.IsSystemAdmin && !await OtherPlatformAdministratorAsync(id))
        {
            return LastPlatformAdministrator;
        }

        if (await HasMoreRightsAsync(_db, _current, id, user.TenantId))
        {
            return MoreRights;
        }

        if (deleteMailbox)
        {
            // Only the one here: a mailbox in another tenant belongs to that tenant.
            await _db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == user.TenantId && m.OwnerUserId == id && m.Type == MailboxType.Personal).ExecuteDeleteAsync();
        }

        IReadOnlyList<StoppedForwarding> stopped = await _mailboxes.StopForwardingOfAsync(id);
        _db.Users.Remove(user);
        await _db.SaveChangesAsync();
        if (own is not null)
        {
            await own.CommitAsync();
        }

        _cache.InvalidateUser(id);
        await LogAsync(deleteMailbox ? $"The person '{user.DisplayName}' was deleted with the personal mailbox." : $"The person '{user.DisplayName}' was deleted.", user.TenantId);
        foreach (StoppedForwarding forwarding in stopped)
        {
            await _mailboxes.TellAsync(forwarding);
        }

        // Last: it writes a file, and the log is to say what happened also when that fails.
        if (_access is not null && user.ExternalSubject is { } subject)
        {
            await _access.ForgetAsync(subject);
        }

        return null;
    }

    private Task LogAsync(string message, long tenantId) => _log.InfoAsync(ActivityCategory.Admin, message, tenantId: tenantId, userId: _current.UserId);

    /// <returns>Whether anything changed.</returns>
    private async Task<bool> SetRolesAsync(User user, long[] roleIds)
    {
        // Only roles of the user's own tenant can be assigned, and nobody hands out (or takes away) rights they do not hold themselves:
        // a role with a permission the acting person lacks stays exactly as it is. The roles the person has in other tenants are none of our business.
        List<Role> tenantRoles = await _db.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => r.TenantId == user.TenantId).ToListAsync();
        bool Manageable(Role role) => _current.IsSystemAdmin || role.Permissions.All(_current.Can);
        HashSet<long> ofTenant = tenantRoles.Select(r => r.Id).ToHashSet();
        HashSet<long> allowed = tenantRoles.Where(r => roleIds.Contains(r.Id) && Manageable(r)).Select(r => r.Id).ToHashSet();
        HashSet<long> untouchable = tenantRoles.Where(r => !Manageable(r)).Select(r => r.Id).ToHashSet();

        List<UserRole> current = await _db.UserRoles.Where(ur => ur.UserId == user.Id && ofTenant.Contains(ur.RoleId)).ToListAsync();
        _db.UserRoles.RemoveRange(current.Where(ur => !allowed.Contains(ur.RoleId) && !untouchable.Contains(ur.RoleId)));

        HashSet<long> have = current.Select(ur => ur.RoleId).ToHashSet();
        foreach (long roleId in allowed.Where(id => !have.Contains(id)))
        {
            _db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = roleId });
        }

        return await _db.SaveChangesAsync() > 0;
    }

    /// <param name="user">Whose profile changes; null: a new person.</param>
    private static string? ValidateProfile(UserInput input, User? user)
    {
        if (string.IsNullOrWhiteSpace(input.DisplayName))
        {
            return NameMissing;
        }

        if (input.DisplayName.Trim().Length > NameLength)
        {
            return NameTooLong;
        }

        string? contact = Clean(input.ContactEmail);
        return contact is null || contact == user?.ContactEmail || MailAddresses.IsValid(contact) ? null : ContactInvalid;
    }

    private static void ApplyProfile(User user, UserInput input)
    {
        user.DisplayName = input.DisplayName.Trim();
        user.ContactEmail = Clean(input.ContactEmail);
        user.JobTitle = Clean(input.JobTitle);
        user.Phone = Clean(input.Phone);
        user.Salutation = Clean(input.Salutation);
        user.Title = Clean(input.Title);
        user.FirstName = Clean(input.FirstName);
        user.LastName = Clean(input.LastName);
        user.Department = Clean(input.Department);
        user.Mobile = Clean(input.Mobile);
        user.Fax = Clean(input.Fax);
    }

    private static string? NameOrNull(string? typed) => AccountNames.Normalize(typed) is { Length: > 0 } name ? name : null;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
