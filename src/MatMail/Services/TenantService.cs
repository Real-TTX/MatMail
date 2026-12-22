using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>The first administrator of a new tenant: a user with the built-in Administrator role, who sets a password of their own at the first sign-in.</summary>
/// <param name="Username">The name the person signs in with: an e-mail address, or a username.</param>
public sealed record FirstAdministrator(string Username, string DisplayName, string Password);

/// <summary>Creating and removing tenants. A new tenant gets its built-in roles, its "Unassigned" mailbox and, from the platform, its first administrator.</summary>
public sealed class TenantService
{
    public const string AdministratorRoleName = "Administrator";
    public const string UserRoleName = "User";

    private readonly IServiceScopeFactory _scopes;
    private readonly CurrentUser _current;

    public TenantService(IServiceScopeFactory scopes, CurrentUser current)
    {
        _scopes = scopes;
        _current = current;
    }

    /// <summary>Creates a tenant, with its first administrator or not at all. Returns the tenant or an error text (English source string).</summary>
    public async Task<(Tenant? Tenant, string? Error)> CreateAsync(string? name, string? description, long? actingUserId = null, FirstAdministrator? firstAdministrator = null)
    {
        // Writes to a tenant other than the one the actor works in are refused by the DbContext guard, so
        // this runs in its own unrestricted scope (still attributed to the acting user).
        using IServiceScope scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(actingUserId ?? _current.UserId, null, true, Permissions.All);
        IServiceProvider services = scope.ServiceProvider;
        var db = services.GetRequiredService<MatMailDbContext>();

        await using IDbContextTransaction? transaction = await services.GetRequiredService<AccountNames>().BeginAsync();
        (Tenant? tenant, string? error) = await AddAsync(db, services.GetRequiredService<MailboxService>(), name, description);
        if (tenant is null)
        {
            return (null, error);
        }

        if (firstAdministrator is not null)
        {
            (string? email, string? username) = AccountNames.Split(firstAdministrator.Username);
            (User? administrator, string? userError) = await services.GetRequiredService<UserService>().CreateAsync(
                new UserInput
                {
                    Email = email,
                    Username = username,
                    DisplayName = firstAdministrator.DisplayName,
                    Password = firstAdministrator.Password,
                    MustChangePassword = true,
                    RoleIds = new[] { await AdministratorRoleIdAsync(db, tenant.Id) },
                    CreateMailbox = false,
                },
                tenant.Id);
            if (administrator is null)
            {
                return (null, userError);   // rolled back: a tenant nobody can administer is not left behind
            }
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }

        return (tenant, null);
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

        if (await db.Tenants.AnyAsync(t => t.Name.ToLower() == trimmed.ToLower()))
        {
            return (null, "A tenant with that name already exists.");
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

    /// <summary>Deletes a tenant with everything in it (users, mailboxes, messages). Returns an error text or null.</summary>
    public async Task<string?> DeleteAsync(long tenantId)
    {
        if (_current.TenantId == tenantId)
        {
            return "You cannot delete the tenant you are working in. Switch to another tenant first.";
        }

        using IServiceScope scope = _scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(_current.UserId, null, true, Permissions.All);
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();

        if (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == tenantId && u.IsSystemAdmin))
        {
            return "This tenant contains a system administrator. Move or remove that user first.";
        }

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

        return null;
    }
}
