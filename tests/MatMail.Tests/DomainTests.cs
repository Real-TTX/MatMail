using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// Whose domain is it (<see cref="DomainService"/>): only addresses of a confirmed domain prove who somebody is, so nobody confirms their own.
/// Company A is the seed with the confirmed example.test, company B has none yet.
/// </summary>
public class DomainTests : IAsyncLifetime
{
    private static readonly string[] Manager = [Permissions.DomainsManage, Permissions.MailboxesManage, Permissions.MailUse];

    private TestHost _host = null!;
    private Seed _seed = null!;
    private Tenant _b = null!;
    private User _boss = null!;
    private User _root = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _seed = await _host.SeedAsync();
        using IServiceScope scope = _host.Scope();
        (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null);
        Assert.Null(error);
        _b = tenant!;
        _boss = await _host.CreateUserAsync(_b.Id, "boss");
        _root = await _host.CreateUserAsync(_seed.Tenant.Id, "root", isSystemAdmin: true);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [DbFact]
    public async Task Only_a_platform_administrator_confirms_a_domain()
    {
        long id = await AddAsync(_boss, "company-b.example");
        Assert.False(await IsConfirmedAsync(id));

        // neither whoever manages the domains nor somebody of another company
        Assert.Equal("Only platform administrators can do this.", await AsAsync(_boss, s => s.ConfirmAsync(id)));
        Assert.Equal("Only platform administrators can do this.", await AsAsync(_seed.Alice, s => s.ConfirmAsync(id)));
        Assert.Null((await AsAsync(_boss, s => s.SaveAsync(id, new DomainInput { Notes = "ours" }))).Error);
        Assert.False(await IsConfirmedAsync(id));
        Assert.DoesNotContain(await LogsAsync(), l => l.Message.Contains("was confirmed"));

        // the platform administrator has their own company open
        Assert.Null(await AsAsync(_root, s => s.ConfirmAsync(id)));
        Assert.True(await IsConfirmedAsync(id));
        Assert.Null(await AsAsync(_root, s => s.ConfirmAsync(id)));   // once more changes nothing
        ActivityLog line = Assert.Single(await LogsAsync(), l => l.Message == "The domain 'company-b.example' was confirmed.");
        Assert.Equal((_b.Id, _root.Id), (line.TenantId, line.UserId));
        Assert.Equal("The domain does not exist.", await AsAsync(_root, s => s.ConfirmAsync(4711)));
    }

    [DbFact]
    public async Task A_domain_is_confirmed_at_once_by_the_platform_or_while_there_is_one_company()
    {
        Assert.True(await IsConfirmedAsync(await AddAsync(_root, "by-the-platform.example")));
        Assert.False(await IsConfirmedAsync(await AddAsync(_seed.Alice, "second.example")));

        await _host.ReadAsync(db => db.Tenants.Where(t => t.Id == _b.Id).ExecuteDeleteAsync());
        Assert.True(await IsConfirmedAsync(await AddAsync(_seed.Alice, "alone.example")));
    }

    [DbFact]
    public async Task A_domain_that_was_deleted_and_added_again_takes_in_nobody()
    {
        await _host.WriteAsync(db =>
        {
            db.Domains.Add(new Domain { TenantId = _b.Id, Name = "moved.example", VerifiedDate = DateTime.UtcNow, TakesNewPeople = true });
            return Task.CompletedTask;
        });
        long before = await _host.ReadAsync(db => db.Domains.Where(d => d.Name == "moved.example").Select(d => d.Id).SingleAsync());

        // it stays while a mailbox has an address of it, and nobody deletes the domain of another company
        long mailbox = await SharedAsync(_boss, "sales@moved.example");
        Assert.Equal("Remove the addresses of this domain first.", await AsAsync(_boss, s => s.DeleteAsync(before)));
        Assert.Equal("The domain does not exist.", await AsAsync(_seed.Alice, s => s.DeleteAsync(before)));
        await _host.ReadAsync(db => db.Mailboxes.Where(m => m.Id == mailbox).ExecuteDeleteAsync());
        Assert.Null(await AsAsync(_boss, s => s.DeleteAsync(before)));

        long after = await AddAsync(_boss, "moved.example");
        Domain again = await _host.ReadAsync(db => db.Domains.AsNoTracking().SingleAsync(d => d.Id == after));
        Assert.Equal((null, false), (again.VerifiedDate, again.TakesNewPeople));
        Assert.Null(await CheckEmailAsync("somebody@moved.example"));   // nor does it keep the address from anybody else
    }

    [DbFact]
    public async Task A_domain_that_goes_to_another_company_leaves_nobody_with_a_proof_of_its_addresses()
    {
        long moved = await _host.ReadAsync(async db =>
        {
            var domain = new Domain { TenantId = _b.Id, Name = "moved.example", VerifiedDate = DateTime.UtcNow };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            return domain.Id;
        });
        User eva = await PersonAsync("eva@moved.example", createMailbox: true);
        User outside = await PersonAsync("eva@not-moved.example", createMailbox: false);
        await ConfirmEmailAsync(outside);
        Assert.Equal(eva.Id, await ProvenAsync("eva@moved.example"));

        // company B lets go of it, and company A gets it
        await _host.ReadAsync(db => db.Mailboxes.Where(m => m.OwnerUserId == eva.Id).ExecuteDeleteAsync());
        Assert.Null(await AsAsync(_boss, s => s.DeleteAsync(moved)));
        Assert.True(await IsConfirmedAsync(await AddAsync(_root, "moved.example")));

        // an invitation or a right for this address is not for the person of company B any more, who still signs in with it
        Assert.Null(await ProvenAsync("eva@moved.example"));
        Assert.Equal(eva.Id, (await _host.SignInAsync("eva@moved.example", TwoFactorTestExtensions.Password, SignInPurpose.Web)).User?.Id);
        Assert.Equal(outside.Id, await ProvenAsync("eva@not-moved.example"));
    }

    [DbFact]
    public async Task Deleting_a_domain_nobody_confirmed_takes_no_proof_away()
    {
        // entered by mistake: it has proven no address, so the person did it themselves
        User eva = await PersonAsync("eva@big-provider.example", createMailbox: false);
        await ConfirmEmailAsync(eva);
        long id = await AddAsync(_boss, "big-provider.example");

        Assert.Null(await AsAsync(_boss, s => s.DeleteAsync(id)));

        Assert.Equal(eva.Id, await ProvenAsync("eva@big-provider.example"));
    }

    [DbFact]
    public async Task The_name_of_a_domain_does_not_change()
    {
        long id = await AddAsync(_root, "harmless.example");
        (long? saved, string? error) = await AsAsync(_seed.Alice, s => s.SaveAsync(id, new DomainInput { Name = "big-provider.example", IsActive = false, Notes = " note " }));

        Assert.Equal((id, null), (saved, error));
        Domain domain = await _host.ReadAsync(db => db.Domains.AsNoTracking().SingleAsync(d => d.Id == id));
        Assert.Equal(("harmless.example", false, "note"), (domain.Name, domain.IsActive, domain.Notes));
        Assert.True(await IsConfirmedAsync(id));
    }

    [DbFact]
    public async Task A_name_nobody_can_have_and_a_mailbox_of_somebody_else_are_refused()
    {
        foreach (string name in new[] { "", "no domain", "anna@example.com" })
        {
            Assert.Equal((name, "This is not a valid domain name."), (name, (await AsAsync(_boss, s => s.SaveAsync(null, new DomainInput { Name = name }))).Error));
        }

        Assert.Equal("This domain is already registered.", (await AsAsync(_boss, s => s.SaveAsync(null, new DomainInput { Name = " EXAMPLE.test " }))).Error);
        Assert.Equal(
            "The mailbox does not exist.",
            (await AsAsync(_boss, s => s.SaveAsync(null, new DomainInput { Name = "company-b.example", CatchAllMailboxId = _seed.AliceMailbox.Id }))).Error);
        long foreign = await SeedDomainAsync();
        Assert.Equal("The domain does not exist.", (await AsAsync(_boss, s => s.SaveAsync(foreign, new DomainInput()))).Error);
        Assert.Equal(0, await _host.ReadAsync(db => db.Domains.CountAsync(d => d.TenantId == _b.Id)));

        long mailbox = await _host.ReadAsync(db => db.Mailboxes.Where(m => m.Name == "Info").Select(m => m.Id).SingleAsync());
        Assert.Null((await AsAsync(_seed.Alice, s => s.SaveAsync(null, new DomainInput { Name = "caught.example", CatchAllMailboxId = mailbox }))).Error);
    }

    // ---- the address of a mailbox ----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_mailbox_gets_only_an_address_of_the_own_company_and_nothing_is_left_of_a_refused_one()
    {
        Assert.Equal("Add a domain first.", (await CreateSharedAsync(_boss, "sales@company-b.example")).Error);
        await AddAsync(_boss, "company-b.example");
        Assert.Equal("The mailbox needs an address of your company.", (await CreateSharedAsync(_boss, "sales@gmail.example")).Error);
        Assert.Equal("The mailbox needs an address of your company.", (await CreateSharedAsync(_boss, "sales@example.test")).Error);   // that somebody else has it is not told
        Assert.Equal("The e-mail address is not valid.", (await CreateSharedAsync(_boss, "sales")).Error);
        Assert.Equal("Name is required.", (await CreateSharedAsync(_boss, "sales@company-b.example", name: " ")).Error);
        Assert.Equal(0, await _host.ReadAsync(db => db.Mailboxes.CountAsync(m => m.TenantId == _b.Id && m.Type != MailboxType.Unassigned)));
        Assert.Equal(1, await _host.ReadAsync(db => db.Domains.CountAsync(d => d.TenantId == _b.Id)));

        // the right one works while the domain waits, once
        Assert.NotNull((await CreateSharedAsync(_boss, "Sales@Company-B.example")).Id);
        Assert.Equal("This address is already in use.", (await CreateSharedAsync(_boss, "sales@company-b.example")).Error);
    }

    [DbFact]
    public async Task Only_who_says_so_registers_the_domain_with_an_address_and_a_catch_all_is_never_the_main_address()
    {
        using IServiceScope scope = _host.ScopeAs(_boss, Manager);
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        Mailbox box = await mailboxes.CreateMailboxAsync("Sales", MailboxType.Shared, null);

        Assert.Equal("Add a domain first.", await mailboxes.AddAddressAsync(box, "sales@company-b.example", isPrimary: true));
        Assert.Null(await mailboxes.AddAddressAsync(box, "sales@company-b.example", isPrimary: true, registerDomain: true));
        Assert.Null((await db.Domains.SingleAsync()).VerifiedDate);
        Assert.Null(await mailboxes.AddAddressAsync(box, "*@company-b.example", isPrimary: true));
        Assert.Equal(["sales@company-b.example"], await db.MailboxAliases.Where(a => a.IsPrimary).Select(a => a.Address).ToListAsync());

        // a changed address goes the same way; an unchanged one is not asked again
        MailboxAlias sales = await db.MailboxAliases.SingleAsync(a => a.IsPrimary);
        Assert.Equal("This domain belongs to another company.", await mailboxes.ChangeAddressAsync(box.Id, sales.Id, new AddressInput("sales@example.test", true, RegisterDomain: true)));
        Assert.Equal("This address is already in use.", await mailboxes.ChangeAddressAsync(box.Id, sales.Id, new AddressInput("*@company-b.example", true)));
        Assert.Null(await mailboxes.ChangeAddressAsync(box.Id, sales.Id, new AddressInput("SALES@company-b.example", true, CanSend: false)));
        Assert.Null(await mailboxes.ChangeAddressAsync(box.Id, sales.Id, new AddressInput("office@company-b.example", true)));
        Assert.Equal("The mailbox does not exist.", await mailboxes.ChangeAddressAsync(_seed.AliceMailbox.Id, sales.Id, new AddressInput("x@company-b.example", true)));
        Assert.Equal(["office@company-b.example", "*@company-b.example"], await mailboxes.GetAddressesAsync(box.Id));

        Assert.False(await mailboxes.DeleteAddressAsync(_seed.AliceMailbox.Id, sales.Id));
        Assert.True(await mailboxes.DeleteAddressAsync(box.Id, sales.Id));
        Assert.False(await mailboxes.DeleteAddressAsync(box.Id, sales.Id));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private async Task<T> AsAsync<T>(User user, Func<DomainService, Task<T>> act)
    {
        using IServiceScope scope = _host.ScopeAs(user, Manager);
        return await act(scope.ServiceProvider.GetRequiredService<DomainService>());
    }

    private async Task<long> AddAsync(User user, string name)
    {
        (long? id, string? error) = await AsAsync(user, s => s.SaveAsync(null, new DomainInput { Name = name }));
        Assert.Null(error);
        return id!.Value;
    }

    private async Task<(long? Id, string? Error)> CreateSharedAsync(User user, string address, string name = "Sales")
    {
        using IServiceScope scope = _host.ScopeAs(user, Manager);
        return await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateSharedAsync(name, address);
    }

    private async Task<long> SharedAsync(User user, string address)
    {
        (long? id, string? error) = await CreateSharedAsync(user, address);
        Assert.Null(error);
        return id!.Value;
    }

    /// <summary>Somebody of company B.</summary>
    private async Task<User> PersonAsync(string email, bool createMailbox)
    {
        using IServiceScope scope = _host.Scope();
        (User? user, string? error) = await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Email = email, DisplayName = email, Password = TwoFactorTestExtensions.Password, CreateMailbox = createMailbox }, _b.Id);
        Assert.Null(error);
        return user!;
    }

    /// <summary>The person has proven the address themselves, with a link that was sent there.</summary>
    private Task ConfirmEmailAsync(User user) => _host.WriteAsync(async db =>
    {
        User row = await db.Users.SingleAsync(u => u.Id == user.Id);
        row.SetEmail(row.Email, DateTime.UtcNow);
    });

    private async Task<long?> ProvenAsync(string address)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<AccountNames>().FindProvenAsync(address);
    }

    private async Task<string?> CheckEmailAsync(string address)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<AccountNames>().CheckEmailAsync(address, null, _seed.Tenant.Id);
    }

    private Task<bool> IsConfirmedAsync(long id) => _host.ReadAsync(db => db.Domains.AnyAsync(d => d.Id == id && d.VerifiedDate != null));

    private Task<long> SeedDomainAsync() => _host.ReadAsync(db => db.Domains.Where(d => d.Name == TestHost.Domain).Select(d => d.Id).SingleAsync());

    private Task<List<ActivityLog>> LogsAsync() => _host.ReadAsync(db => db.ActivityLogs.AsNoTracking().ToListAsync());
}
