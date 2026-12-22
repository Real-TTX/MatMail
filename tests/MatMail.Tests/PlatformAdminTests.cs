using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>Who administers the platform is decided on the platform; a new tenant gets its first administrator of its own.</summary>
public class PlatformAdminTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private Seed _seed = null!;
    private User _root = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _seed = await _host.SeedAsync();
        _root = await _host.CreateUserAsync(_seed.Tenant.Id, "root", isSystemAdmin: true);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private IServiceScope As(User user) => _host.Scope(c => c.RunAs(user.Id, user.TenantId, user.IsSystemAdmin, Permissions.All, user.DisplayName));

    private async Task<bool> IsPlatformAdminAsync(long userId)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.IsSystemAdmin).FirstAsync();
    }

    [DbFact]
    public async Task A_platform_administrator_gives_and_takes_the_platform_and_one_always_stays()
    {
        Tenant other;
        using (IServiceScope scope = _host.Scope())
        {
            other = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Other", null)).Tenant!;
        }

        User outside = await _host.CreateUserAsync(other.Id, "outside");

        using (IServiceScope scope = As(_root))
        {
            var admins = scope.ServiceProvider.GetRequiredService<PlatformAdminService>();
            Assert.Equal((new PlatformCandidate(outside.Id, "outside", "outside", "Other"), null), await admins.FindAsync("  OUTSIDE "));   // a user of another tenant, by username
            Assert.False(await IsPlatformAdminAsync(outside.Id));                // looking is not giving
            Assert.Null(await admins.GrantAsync(outside.Id));
            Assert.NotNull(await admins.GrantAsync(outside.Id));                 // already one
            Assert.NotNull((await admins.FindAsync("outside")).Error);
            Assert.Equal((null, PlatformAdminService.NoAccount), await admins.FindAsync("nobody-here"));
            Assert.Equal((null, PlatformAdminService.NameNeeded), await admins.FindAsync(" "));
            Assert.Equal(PlatformAdminService.NoAccount, await admins.GrantAsync(987654));
            Assert.Equal(new[] { ("Other", "outside"), (_seed.Tenant.Name, "root") }, (await admins.ListAsync()).Select(a => (a.Company, a.AccountName)).OrderBy(a => a.AccountName));
        }

        Assert.True(await IsPlatformAdminAsync(outside.Id));
        Assert.Equal(other.Id, (await _host.Scope().ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters().FirstAsync(u => u.Id == outside.Id)).TenantId);   // their tenant stays

        using (IServiceScope scope = As(_root))
        {
            var admins = scope.ServiceProvider.GetRequiredService<PlatformAdminService>();
            Assert.Null(await admins.RevokeAsync(outside.Id, leaveCompanies: false));
            Assert.NotNull(await admins.RevokeAsync(_root.Id, leaveCompanies: false));   // the last one stays
        }

        Assert.False(await IsPlatformAdminAsync(outside.Id));
        Assert.True(await IsPlatformAdminAsync(_root.Id));
    }

    [DbFact]
    public async Task An_unconfirmed_address_never_becomes_a_platform_administrator()
    {
        // Alice typed the address of the boss into her own account. Nobody has confirmed it, and she must not get the platform for it.
        const string boss = "boss@elsewhere.example";
        await _host.WriteAsync(async db =>
        {
            User alice = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id);
            alice.SetEmail(boss, null);
        });
        User off = await _host.CreateUserAsync(_seed.Tenant.Id, "switched-off");
        await _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == off.Id)).IsActive = false);

        using IServiceScope scope = As(_root);
        var admins = scope.ServiceProvider.GetRequiredService<PlatformAdminService>();
        Assert.Equal((null, PlatformAdminService.NotConfirmed), await admins.FindAsync(boss));
        Assert.Equal((null, PlatformAdminService.SwitchedOff), await admins.FindAsync("switched-off"));
        Assert.Equal(PlatformAdminService.SwitchedOff, await admins.GrantAsync(off.Id));
        Assert.False(await IsPlatformAdminAsync(_seed.Alice.Id));

        // confirmed, it is hers
        await _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail(boss, DateTime.UtcNow));
        Assert.Equal((_seed.Alice.Id, null), ((await admins.FindAsync(boss)).Person?.UserId, (await admins.FindAsync(boss)).Error));
    }

    [DbFact]
    public async Task Taking_the_right_away_also_ends_what_it_opened()
    {
        User second = await _host.CreateUserAsync(_seed.Tenant.Id, "second", isSystemAdmin: true);
        long administered, visited;
        using (IServiceScope scope = As(second))
        {
            var tenants = scope.ServiceProvider.GetRequiredService<TenantService>();
            administered = (await tenants.CreateAsync("Administered", null, new FirstAdministrator(Myself: true))).Tenant!.Id;
            visited = (await tenants.CreateAsync("Visited", null)).Tenant!.Id;
        }

        // In "Visited" the person only has mail: that has nothing to do with the platform and stays.
        await _host.WriteAsync(async db =>
        {
            long mail = await db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == visited && r.Name == TenantService.UserRoleName).Select(r => r.Id).SingleAsync();
            db.TenantMemberships.Add(new TenantMembership { TenantId = visited, UserId = second.Id });
            db.UserRoles.Add(new UserRole { UserId = second.Id, RoleId = mail });
        });
        Task<long[]> CompaniesAsync() => _host.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().Where(m => m.UserId == second.Id).Select(m => m.TenantId).OrderBy(id => id).ToArrayAsync());

        using IServiceScope platform = As(_root);
        var admins = platform.ServiceProvider.GetRequiredService<PlatformAdminService>();
        Assert.Equal(["Administered"], (await admins.ListAsync()).Single(a => a.UserId == second.Id).AdministersToo);

        // without the tick only the right goes
        Assert.Null(await admins.RevokeAsync(second.Id, leaveCompanies: false));
        Assert.Equal(new[] { administered, visited }, await CompaniesAsync());

        Assert.Null(await admins.GrantAsync(second.Id));
        Assert.Null(await admins.RevokeAsync(second.Id, leaveCompanies: true));
        Assert.False(await IsPlatformAdminAsync(second.Id));
        Assert.Equal(new[] { visited }, await CompaniesAsync());
        Assert.False(await _host.ReadAsync(db => db.UserRoles.IgnoreQueryFilters().AnyAsync(ur => ur.UserId == second.Id && ur.Role!.TenantId == administered)));
    }

    [DbFact]
    public async Task Only_a_platform_administrator_decides_who_administers_the_platform()
    {
        Role administrators = await _host.CreateRoleAsync(_seed.Tenant.Id, "Everything", requiresTwoFactor: false, Permissions.All.ToArray());
        User tenantAdmin = await _host.CreateUserAsync(_seed.Tenant.Id, "tenant-admin", isSystemAdmin: false, administrators.Id);

        using IServiceScope scope = _host.Scope(c => c.RunAs(tenantAdmin.Id, tenantAdmin.TenantId, false, Permissions.All, tenantAdmin.DisplayName));
        var admins = scope.ServiceProvider.GetRequiredService<PlatformAdminService>();
        Assert.Equal((null, MembershipService.NotAllowed), await admins.FindAsync("tenant-admin"));
        Assert.Equal(MembershipService.NotAllowed, await admins.GrantAsync(tenantAdmin.Id));
        Assert.Equal(MembershipService.NotAllowed, await admins.RevokeAsync(_root.Id, leaveCompanies: true));
        Assert.True(await IsPlatformAdminAsync(_root.Id));
        Assert.Empty(await admins.ListAsync());
        Assert.False(await IsPlatformAdminAsync(tenantAdmin.Id));
    }

    [DbFact]
    public async Task A_new_tenant_gets_its_first_administrator_and_nothing_is_left_when_that_fails()
    {
        using (IServiceScope scope = As(_root))
        {
            var tenants = scope.ServiceProvider.GetRequiredService<TenantService>();
            (Tenant? created, string? error) = await tenants.CreateAsync("Customer", null, firstAdministrator: new FirstAdministrator(false, "boss@customer.example", "The Boss", "Boss-Passw0rd!"));
            Assert.Null(error);

            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            User boss = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Email == "boss@customer.example");
            Assert.Equal(created!.Id, boss.TenantId);
            Assert.True(boss.MustChangePassword);
            Assert.False(boss.IsSystemAdmin);
            Assert.Equal(new[] { TenantService.AdministratorRoleName }, await db.UserRoles.IgnoreQueryFilters().Where(ur => ur.UserId == boss.Id).Select(ur => ur.Role!.Name).ToArrayAsync());

            // no address, no password or a bad one: no tenant either, and nobody who belongs to none
            foreach (FirstAdministrator wrong in new[]
                     {
                         new FirstAdministrator(false, null, "Nobody", "Boss-Passw0rd!"), new FirstAdministrator(false, "alice", "Alice again", "Boss-Passw0rd!"),
                         new FirstAdministrator(false, "new@customer.example", "New", null), new FirstAdministrator(false, "new@customer.example", "New", "short"),
                     })
            {
                (Tenant? none, string? refused) = await tenants.CreateAsync("Second customer", null, wrong);
                Assert.Null(none);
                Assert.NotNull(refused);
                Assert.False(await db.Tenants.AnyAsync(t => t.Name == "Second customer"));
            }

            Assert.False(await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "new@customer.example"));

            // oneself: a guest with the role of the administrator there, at home where they were
            long own = (await tenants.CreateAsync("My customer", null, new FirstAdministrator(Myself: true))).Tenant!.Id;
            Assert.Equal([new TenantAdministrator("root", "root", true, true)], (await tenants.FindAsync(own))!.Administrators);
            Assert.True((await tenants.FindAsync(own))!.Belongs);
            Assert.Equal(_seed.Tenant.Id, await db.Users.IgnoreQueryFilters().Where(u => u.Id == _root.Id).Select(u => u.TenantId).SingleAsync());

            // somebody who has an account already: they are asked, and nothing is made a second time
            long asked = (await tenants.CreateAsync("Alice's customer", null, new FirstAdministrator(false, $" Alice@{TestHost.Domain} ", "Alice again", "Boss-Passw0rd!"))).Tenant!.Id;
            TenantDetails details = (await tenants.FindAsync(asked))!;
            Assert.Equal([$"alice@{TestHost.Domain}"], details.Invited);
            Assert.Empty(details.Administrators);
            Assert.False(details.Belongs);
            Assert.False(await db.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == asked));
        }
    }
}
