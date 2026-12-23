using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>A platform administrator (<see cref="User.IsSystemAdmin"/>) as the platform lists them, with the tenant they belong to.</summary>
/// <param name="IsDecided">MatIdentity says what the person may do, at every sign-in: taking the right away here would not last.</param>
/// <param name="AdministersToo">The tenants the person administers as a member: they came in by the right, or were asked.</param>
public sealed record PlatformAdministrator(
    long UserId, string Company, string AccountName, string DisplayName, bool IsActive, DateTime? LastLoginDate, bool IsDecided, IReadOnlyList<string> AdministersToo);

/// <summary>Somebody who could become a platform administrator, to be looked at before the right is given.</summary>
/// <param name="Company">The tenant whose administrators manage the account.</param>
public sealed record PlatformCandidate(long UserId, string AccountName, string DisplayName, string Company);

/// <summary>
/// Who administers the platform. That is decided here, on the platform, by a platform administrator – never on the user page of a tenant.
/// A platform administrator is a user of some tenant (their home) and works in every tenant they go into through the platform. The flag is
/// written in a scope of its own that is not bound to a tenant (the guard of the database context refuses rows of other tenants otherwise).
/// </summary>
public sealed class PlatformAdminService(
    IServiceScopeFactory scopes, CurrentUser current, MatMailDbContext db, AccountNames names, MembershipService members, SessionCache cache, ActivityLogger log,
    MatAccess? access = null, MatPlatformSettings? platform = null)
{
    public const string NoAccount = "There is no account with this e-mail.";
    public const string NotConfirmed = "This e-mail address is not confirmed yet.";
    public const string NameNeeded = "Enter an e-mail address or a username.";
    public const string SwitchedOff = "This account is switched off.";
    public const string Decided = "MatIdentity sets the role at every sign-in.";
    private const string AlreadyOne = "This person is a platform administrator already.";
    private const string LastOne = "There must be at least one active platform administrator.";

    public async Task<IReadOnlyList<PlatformAdministrator>> ListAsync()
    {
        if (!current.IsSystemAdmin)
        {
            return [];
        }

        var people = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.IsSystemAdmin)
            .OrderBy(u => u.DisplayName).ThenBy(u => u.Email ?? u.Username)
            .Select(u => new { u.Id, Company = db.Tenants.Where(t => t.Id == u.TenantId).Select(t => t.Name).First(), Account = u.Email ?? u.Username ?? string.Empty, u.DisplayName, IsActive = u.IsActive && u.DirectoryDisabledDate == null, u.LastLoginDate, u.ExternalSubject })
            .ToListAsync();
        ILookup<long, (long Id, string Name)> companies = await AdministeredAsGuestAsync(people.Select(p => p.Id).ToArray());

        var list = new List<PlatformAdministrator>();
        foreach (var person in people)
        {
            list.Add(new PlatformAdministrator(
                person.Id, person.Company, person.Account, person.DisplayName, person.IsActive, person.LastLoginDate, await IsDecidedAsync(person.ExternalSubject),
                companies[person.Id].Select(c => c.Name).ToList()));
        }

        return list;
    }

    private async Task<bool> IsDecidedAsync(string? subject)
        => access is not null && platform is { IdentityEnabled: true } && subject is not null && await access.IsDecidedAsync(subject);

    /// <summary>
    /// The person with this address or username. Only by a name that proves who it is: anybody could have typed the address of somebody else into
    /// their own account, and would get the platform for it.
    /// </summary>
    public async Task<(PlatformCandidate? Person, string? Error)> FindAsync(string? name)
    {
        if (!current.IsSystemAdmin)
        {
            return (null, MembershipService.NotAllowed);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, NameNeeded);
        }

        if (await names.FindProvenAsync(name) is not long userId)
        {
            return (null, (await names.FindAllByAddressAsync(name)).Count > 0 ? NotConfirmed : NoAccount);
        }

        return await LookAtAsync(userId);
    }

    /// <summary>The person as the page shows them before the right is given, or why they cannot get it.</summary>
    private async Task<(PlatformCandidate? Person, string? Error)> LookAtAsync(long userId)
    {
        var person = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsSystemAdmin, IsActive = u.IsActive && u.DirectoryDisabledDate == null, Account = u.Email ?? u.Username ?? string.Empty, u.DisplayName, u.ExternalSubject, Company = db.Tenants.Where(t => t.Id == u.TenantId).Select(t => t.Name).First() })
            .FirstOrDefaultAsync();
        return person is null ? (null, NoAccount)
            : person.IsSystemAdmin ? (null, AlreadyOne)
            : !person.IsActive ? (null, SwitchedOff)
            : await IsDecidedAsync(person.ExternalSubject) ? (null, Decided)   // the right would be gone at the next sign-in
            : (new PlatformCandidate(userId, person.Account, person.DisplayName, person.Company), null);
    }

    /// <summary>Makes a person platform administrator: the one <see cref="FindAsync"/> has shown, by id and not by a name that may mean somebody else by now.</summary>
    public async Task<string?> GrantAsync(long userId)
    {
        if (!current.IsSystemAdmin)
        {
            return MembershipService.NotAllowed;
        }

        (_, string? error) = await LookAtAsync(userId);
        return error ?? await ChangeAsync(userId, true);
    }

    /// <summary>
    /// Takes the platform away from a person (they keep their tenant and their roles there). At least one active platform administrator stays.
    /// </summary>
    /// <param name="leaveCompanies">
    /// Also ends the memberships in which they administer another tenant. Whoever came into a tenant by the right would stay its administrator, and
    /// nobody would notice.
    /// </param>
    public async Task<string?> RevokeAsync(long userId, bool leaveCompanies)
    {
        if (!current.IsSystemAdmin)
        {
            return MembershipService.NotAllowed;
        }

        var person = await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => new { u.IsSystemAdmin, u.ExternalSubject }).FirstOrDefaultAsync();
        if (person is not { IsSystemAdmin: true })
        {
            return person is null ? UserService.NoSuchPerson : null;   // taken away in another window: what they administer has nothing to do with the platform any more
        }

        if (await IsDecidedAsync(person.ExternalSubject))
        {
            return Decided;
        }

        List<long> companies = leaveCompanies ? (await AdministeredAsGuestAsync([userId]))[userId].Select(c => c.Id).ToList() : [];
        string? error = await ChangeAsync(userId, false);
        foreach (long company in companies)
        {
            error ??= await members.EndMembershipAsync(userId, company, deleteMailbox: false, MembershipService.WasRemoved);
        }

        return error;
    }

    /// <summary>The tenants these people administer without being at home there, by the built-in role (whatever somebody has called it).</summary>
    private async Task<ILookup<long, (long Id, string Name)>> AdministeredAsGuestAsync(long[] userIds)
    {
        var roles = await db.UserRoles.IgnoreQueryFilters().AsNoTracking()
            .Where(ur => userIds.Contains(ur.UserId) && ur.Role!.IsBuiltIn && db.TenantMemberships.Any(m => m.UserId == ur.UserId && m.TenantId == ur.Role.TenantId))
            .Select(ur => new { ur.UserId, ur.Role!.TenantId, ur.Role.Permissions, Company = db.Tenants.Where(t => t.Id == ur.Role.TenantId).Select(t => t.Name).First() })
            .ToListAsync();
        return roles.Where(r => TwoFactorPolicy.IsAdministrator(false, r.Permissions)).OrderBy(r => r.Company).ToLookup(r => r.UserId, r => (r.TenantId, r.Company));
    }

    private async Task<string?> ChangeAsync(long userId, bool administrator)
    {
        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(current.UserId, null, true, Permissions.All);
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

        // One at a time: two who take the right from each other would both still find the other one.
        await using IDbContextTransaction? own = await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync();
        User? user = await inner.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null)
        {
            return UserService.NoSuchPerson;
        }

        if (user.IsSystemAdmin == administrator)
        {
            return null;
        }

        if (!administrator && !await inner.Users.IgnoreQueryFilters().AnyAsync(u => u.IsSystemAdmin && u.IsActive && u.DirectoryDisabledDate == null && u.Id != userId))
        {
            return LastOne;
        }

        user.IsSystemAdmin = administrator;
        await inner.SaveChangesAsync();
        await own!.CommitAsync();
        cache.InvalidateUser(user.Id);
        await log.InfoAsync(
            ActivityCategory.Admin, administrator ? $"'{user.AccountName}' became a platform administrator." : $"'{user.AccountName}' is no longer a platform administrator.",
            userId: current.UserId);
        return null;
    }
}
