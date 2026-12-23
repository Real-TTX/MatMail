using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>
/// Who administers a new tenant: whoever creates it, or somebody else. Somebody else with a free address becomes a new person with the built-in
/// role Administrator, who sets a password of their own at the first sign-in. An address that belongs to somebody already, or no password while
/// people sign in through MatIdentity, becomes an invitation: only its owner can accept it.
/// </summary>
public sealed record FirstAdministrator(bool Myself, string? Email = null, string? DisplayName = null, string? Password = null);

/// <summary>Somebody who administers a tenant.</summary>
/// <param name="IsGuest">At home in another tenant.</param>
public sealed record TenantAdministrator(string Name, string AccountName, bool IsGuest, bool IsActive);

/// <summary>A tenant as the platform shows it.</summary>
/// <param name="Invited">Addresses that have an open invitation as an administrator.</param>
/// <param name="Belongs">Whoever looks is at home there or a member.</param>
/// <param name="IsOwn">Whoever looks is at home there: it can be neither switched off nor deleted.</param>
/// <param name="AlsoElsewhere">People who are at home there and work in other tenants as well.</param>
public sealed record TenantDetails(
    long Id, string Name, string? Description, bool IsActive, IReadOnlyList<TenantAdministrator> Administrators, IReadOnlyList<string> Invited, bool Belongs,
    bool IsOwn, IReadOnlyList<string> AlsoElsewhere);

/// <summary>Creating, changing and removing tenants. A new tenant gets its built-in roles, its "Unassigned" mailbox and, from the platform, its first administrator.</summary>
public sealed class TenantService
{
    public const string AdministratorRoleName = "Administrator";
    public const string UserRoleName = "User";
    public const int NameLength = 200;
    public const string NameTaken = "A company with this name already exists.";
    public const string NameTooLong = "The name is too long.";
    public const string NoTenant = "The company does not exist.";
    public const string OwnStaysOn = "You cannot switch off your own company.";
    public const string HasPlatformAdministrator = "A platform administrator belongs to this company. Take that right away first.";

    private readonly IServiceScopeFactory _scopes;
    private readonly CurrentUser _current;
    private readonly InvitationNotice _notice;
    private readonly ActivityLogger _log;
    private readonly MatPlatformSettings? _platform;

    /// <param name="platform">Whether people sign in through MatIdentity; not there outside the web application.</param>
    public TenantService(IServiceScopeFactory scopes, CurrentUser current, InvitationNotice notice, ActivityLogger log, MatPlatformSettings? platform = null)
    {
        _scopes = scopes;
        _current = current;
        _notice = notice;
        _log = log;
        _platform = platform;
    }

    // ---- a new tenant ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a tenant, with its first administrator or not at all. Returns the tenant or an error text (English source string).</summary>
    public async Task<(Tenant? Tenant, string? Error)> CreateAsync(string? name, string? description, FirstAdministrator? firstAdministrator = null)
    {
        using IServiceScope scope = OwnScope();
        IServiceProvider services = scope.ServiceProvider;
        var db = services.GetRequiredService<MatMailDbContext>();

        await using IDbContextTransaction? transaction = await services.GetRequiredService<AccountNames>().BeginAsync();
        (Tenant? tenant, string? error) = await AddAsync(db, services.GetRequiredService<MailboxService>(), name, description);
        if (tenant is null)
        {
            return (null, error);
        }

        // Inside the same transaction: a tenant nobody can administer is not left behind.
        FirstOne? first = firstAdministrator is null ? null : await AddFirstAsync(services, db, tenant.Id, firstAdministrator);
        if (first?.Error is not null)
        {
            return (null, first.Error);
        }

        await transaction!.CommitAsync();

        await _log.InfoAsync(ActivityCategory.Admin, $"The tenant '{tenant.Name}' was created.", tenantId: tenant.Id, userId: _current.UserId);
        if (first is not null)
        {
            await TellAsync(services, tenant.Id, first);
        }

        return (tenant, null);
    }

    /// <summary>What became of the first administrator: what to write into the log and who has to be told once it is certain, or what is wrong.</summary>
    private sealed record FirstOne(string? Error, string Line = "", long? UserId = null, TenantInvitation? Invitation = null);

    private async Task<FirstOne> AddFirstAsync(IServiceProvider services, MatMailDbContext db, long tenantId, FirstAdministrator wanted)
    {
        long role = await AdministratorRoleIdAsync(db, tenantId);
        if (wanted.Myself)
        {
            return await AddMyselfAsync(db, tenantId, role);
        }

        string address = AccountNames.Normalize(wanted.Email);
        if (address.Length == 0)
        {
            return new FirstOne(UserService.EmailMissing);
        }

        if (wanted.DisplayName?.Trim().Length > NameLength)
        {
            return new FirstOne(NameTooLong);
        }

        string? taken = await services.GetRequiredService<AccountNames>().CheckEmailAsync(address, null, tenantId);
        bool withoutPassword = string.IsNullOrEmpty(wanted.Password) && _platform is { IdentityEnabled: true };
        if (taken == AccountNames.EmailTaken || (taken is null && withoutPassword))
        {
            return await InviteFirstAsync(db, tenantId, role, address);
        }

        (User? person, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput
            {
                Email = address,
                DisplayName = wanted.DisplayName ?? string.Empty,
                Password = wanted.Password,
                MustChangePassword = true,
                RoleIds = [role],
                CreateMailbox = false,
            },
            tenantId);
        return person is null ? new FirstOne(error) : new FirstOne(null, $"The person '{person.DisplayName}' was added.");
    }

    private async Task<FirstOne> AddMyselfAsync(MatMailDbContext db, long tenantId, long role)
    {
        User? me = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == _current.UserId && u.IsActive && u.IsSystemAdmin);   // as it is now, not as the session has it
        if (me is null)
        {
            return new FirstOne(MembershipService.NotAllowed);
        }

        MembershipService.AddMember(db, tenantId, me.Id, [role]);
        await db.SaveChangesAsync();
        return new FirstOne(null, $"The platform administrator '{me.AccountName}' was added as an administrator.", me.Id);
    }

    private static async Task<FirstOne> InviteFirstAsync(MatMailDbContext db, long tenantId, long role, string address)
    {
        var invitation = new TenantInvitation { TenantId = tenantId, Identifier = address, RoleIds = [role], ExpiresDate = DateTime.UtcNow + MembershipService.InvitationLifetime };
        db.TenantInvitations.Add(invitation);
        await db.SaveChangesAsync();
        return new FirstOne(null, $"'{address}' was invited to join the tenant.", null, invitation);
    }

    private async Task TellAsync(IServiceProvider services, long tenantId, FirstOne first)
    {
        await _log.InfoAsync(ActivityCategory.Admin, first.Line, tenantId: tenantId, userId: _current.UserId);
        long? sees = first.Invitation is null ? first.UserId : await services.GetRequiredService<AccountNames>().FindProvenAsync(first.Invitation.Identifier);
        if (sees is long userId)
        {
            services.GetRequiredService<SessionCache>().InvalidateUser(userId);   // one more tenant or invitation at their switcher
        }

        if (first.Invitation is { Id: long id })
        {
            long? by = _current.UserId;
            _ = Task.Run(() => _notice.SendAsync(id, by));   // the message to the person must not hold up the answer
        }
    }

    /// <summary>
    /// Writes to a tenant other than the one the actor works in are refused by the guard of the database context, so this service works in a scope of
    /// its own that is not bound to a tenant (still in the name of whoever acts).
    /// </summary>
    private IServiceScope OwnScope()
    {
        IServiceScope scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(_current.UserId, null, true, Permissions.All);
        return scope;
    }

    internal static Task<long> AdministratorRoleIdAsync(MatMailDbContext db, long tenantId)
        => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == tenantId && r.Name == AdministratorRoleName).Select(r => r.Id).FirstAsync();

    /// <summary>The tenant with its two roles and its "Unassigned" mailbox, inside the transaction of the caller and in a scope that is not bound to a tenant.</summary>
    internal static async Task<(Tenant? Tenant, string? Error)> AddAsync(MatMailDbContext db, MailboxService mailboxes, string? name, string? description)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (null, "Name is required.");
        }

        if (trimmed.Length > NameLength)
        {
            return (null, NameTooLong);
        }

        if (await db.Tenants.AnyAsync(t => t.Name.ToLower() == trimmed.ToLower()))
        {
            return (null, NameTaken);
        }

        var tenant = new Tenant { Name = trimmed, Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim() };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        db.Roles.AddRange(
            new Role
            {
                TenantId = tenant.Id,
                Name = AdministratorRoleName,
                Description = "Manages everything inside this tenant.",
                IsBuiltIn = true,
                Permissions = Permissions.All.ToArray(),
            },
            new Role
            {
                TenantId = tenant.Id,
                Name = UserRoleName,
                Description = "Uses mail; no administration.",
                IsBuiltIn = true,
                Permissions = Permissions.UserDefaults.ToArray(),
            });
        await db.SaveChangesAsync();

        await mailboxes.GetUnassignedMailboxAsync(tenant.Id);
        return (tenant, null);
    }

    // ---- one tenant ------------------------------------------------------------------------------------------------------------------------

    /// <summary>A tenant with the people who administer it; null: it does not exist (any more).</summary>
    public async Task<TenantDetails?> FindAsync(long tenantId, CancellationToken cancel = default)
    {
        using IServiceScope scope = OwnScope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        Tenant? tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, cancel);
        if (tenant is null)
        {
            return null;
        }

        long? role = (await MembershipService.BuiltInRoleAsync(db, tenantId, administrator: true, cancel))?.Id;
        List<TenantAdministrator> administrators = await db.Users.AsNoTracking()
            .Where(u => db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == role))
            .OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
            .Select(u => new TenantAdministrator(u.DisplayName, u.Email ?? u.Username ?? string.Empty, u.TenantId != tenantId, u.IsActive && u.DirectoryDisabledDate == null))
            .ToListAsync(cancel);

        DateTime now = DateTime.UtcNow;
        List<TenantInvitation> invited = await db.TenantInvitations.AsNoTracking()
            .Where(i => i.TenantId == tenantId && i.State == InvitationState.Open && i.ExpiresDate > now).OrderBy(i => i.Identifier).ToListAsync(cancel);
        bool own = await db.Users.AnyAsync(u => u.Id == _current.UserId && u.TenantId == tenantId, cancel);
        bool belongs = own || await db.TenantMemberships.AnyAsync(m => m.UserId == _current.UserId && m.TenantId == tenantId, cancel);
        List<string> elsewhere = await db.Users
            .Where(u => u.TenantId == tenantId && db.TenantMemberships.Any(m => m.UserId == u.Id))
            .OrderBy(u => u.DisplayName).Select(u => u.DisplayName).ToListAsync(cancel);
        return new TenantDetails(
            tenant.Id, tenant.Name, tenant.Description, tenant.IsActive, administrators,
            invited.Where(i => role is long id && i.RoleIds.Contains(id)).Select(i => i.Identifier).ToList(), belongs, own, elsewhere);
    }

    /// <summary>Saves the name, the description and whether the tenant is on. Returns an error text or null.</summary>
    public async Task<string?> UpdateAsync(long tenantId, string? name, string? description, bool isActive)
    {
        using IServiceScope scope = OwnScope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        await using IDbContextTransaction? own = await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync();   // as when one is made: two at once could take the same name
        Tenant? tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant is null)
        {
            return NoTenant;
        }

        string trimmed = (name ?? string.Empty).Trim();
        string? error = trimmed.Length == 0 ? UserService.NameMissing
            : trimmed.Length > NameLength ? NameTooLong
            : await db.Tenants.AnyAsync(t => t.Id != tenantId && t.Name.ToLower() == trimmed.ToLower()) ? NameTaken
            : !isActive && tenantId == (_current.HomeTenantId ?? _current.TenantId) ? OwnStaysOn   // everybody they work with would be out, and nobody means that
            : null;
        if (error is not null)
        {
            return error;
        }

        tenant.Name = trimmed;
        tenant.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        tenant.IsActive = isActive;
        await db.SaveChangesAsync();
        await own!.CommitAsync();
        scope.ServiceProvider.GetRequiredService<SessionCache>().Clear();   // the name is in every session of its people; one that has it open ends or goes home when it is off
        return null;
    }

    /// <summary>Deletes a tenant with everything in it (users, mailboxes, messages). Returns an error text or null.</summary>
    public async Task<string?> DeleteAsync(long tenantId)
    {
        using IServiceScope scope = OwnScope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();

        // Also keeps whoever asks from deleting their own home.
        if (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == tenantId && u.IsSystemAdmin))
        {
            return HasPlatformAdministrator;
        }

        string? name = await db.Tenants.Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync();

        string[] identities = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && u.ExternalSubject != null).Select(u => u.ExternalSubject!).ToArrayAsync();

        // Its people go with it, also where they are guests: what they forward out of other tenants stops, as when one of them is deleted.
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
        var stopped = new List<StoppedForwarding>();
        foreach (long guest in await db.TenantMemberships.IgnoreQueryFilters().Where(m => m.User!.TenantId == tenantId).Select(m => m.UserId).Distinct().ToListAsync())
        {
            stopped.AddRange(await mailboxes.StopForwardingOfAsync(guest));
        }

        // Large message tables: delete in SQL instead of loading the graph.
        await db.Tenants.Where(t => t.Id == tenantId).ExecuteDeleteAsync();
        await transaction.CommitAsync();

        scope.ServiceProvider.GetRequiredService<SessionCache>().Clear();
        foreach (StoppedForwarding forwarding in stopped.Where(s => s.TenantId != tenantId))
        {
            await mailboxes.TellAsync(forwarding);
        }

        if (name is not null)
        {
            await _log.InfoAsync(ActivityCategory.Admin, $"The tenant '{name}' was deleted.", userId: _current.UserId);   // of the platform: its own events went with it
        }

        // Last, as when one person is deleted: it writes a file, and the log is to say what happened also when that fails.
        if (scope.ServiceProvider.GetService<MatAccess>() is { } access)
        {
            foreach (string subject in identities)
            {
                await access.ForgetAsync(subject);
            }
        }

        return null;
    }
}
