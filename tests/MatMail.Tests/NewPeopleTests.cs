using System.Net;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// Where somebody goes who comes from MatIdentity for the first time (<see cref="NewPeopleService"/>), who decides that, and how a connection with
/// MatIdentity ends (<see cref="ExternalSignInService.DisconnectAsync"/>). A wrong answer here puts a stranger into a company or gives them the
/// account of somebody else, so every test also says what still works. The company "Home" (seed) has the confirmed domain example.test.
/// </summary>
public sealed class NewPeopleTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private Seed _seed = null!;
    private User _platform = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: services => services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, o =>
        {
            o.Backchannel = new HttpClient(_identity);
            o.MetadataAddress = "http://identity.test/.well-known/openid-configuration";
        }));
        _seed = await _host.SeedAsync();
        _platform = await _host.CreateUserAsync(_seed.Tenant.Id, "platform", isSystemAdmin: true);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private readonly StandInIdentity _identity = new();

    private sealed class StandInIdentity : HttpMessageHandler
    {
        public Func<CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"authorization_endpoint":"http://identity.test/connect/authorize"}"""),
        });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Answer(cancellationToken);
    }

    private static ExternalPerson Person(string subject, string? email, bool confirmed = true, string? role = null) => new(subject, email, subject, null, role, confirmed);

    private async Task<ExternalSignInResult> SignInAsync(string subject, string? email, bool confirmed = true, string? role = null)
    {
        using IServiceScope scope = _host.Scope(_ => { });   // the callback of MatIdentity: nobody is signed in
        return await scope.ServiceProvider.GetRequiredService<ExternalSignInService>().SignInAsync(Person(subject, email, confirmed, role));
    }

    private async Task<ExternalSignInResult> JoinAsync(ExternalPerson person, long invitationId)
    {
        using IServiceScope scope = _host.Scope(_ => { });
        return await scope.ServiceProvider.GetRequiredService<ExternalSignInService>().JoinAsync(person, invitationId);
    }

    private async Task<string?> SaveAsync(long? tenantId, bool nobody = false, params long[] domainIds)
    {
        using IServiceScope scope = _host.ScopeAs(_platform);
        return await scope.ServiceProvider.GetRequiredService<NewPeopleService>().SaveAsync(tenantId, nobody, domainIds);
    }

    private async Task<NewPeopleView> ViewAsync()
    {
        using IServiceScope scope = _host.ScopeAs(_platform);
        return (await scope.ServiceProvider.GetRequiredService<NewPeopleService>().GetAsync())!;
    }

    private async Task<Tenant> CreateCompanyAsync(string name)
    {
        using IServiceScope scope = _host.Scope();
        (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(name, null);
        Assert.Null(error);
        return tenant!;
    }

    private async Task<Domain> AddDomainAsync(Tenant tenant, string name, bool confirmed)
    {
        Domain domain = DomainService.New(tenant.Id, name, confirmed);
        await _host.WriteAsync(db => db.Domains.AddAsync(domain).AsTask());
        return domain;
    }

    private async Task<TenantInvitation> InviteAsync(Tenant tenant, string email, params long[] roleIds)
    {
        var invitation = new TenantInvitation { TenantId = tenant.Id, Identifier = email, RoleIds = roleIds, ExpiresDate = DateTime.UtcNow.AddDays(1) };
        await _host.WriteAsync(db => db.TenantInvitations.AddAsync(invitation).AsTask());
        return invitation;
    }

    private Task<InvitationState> StateAsync(TenantInvitation invitation)
        => _host.ReadAsync(db => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation.Id).Select(i => i.State).SingleAsync());

    private Task<int> PeopleAsync() => _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync());

    private Task<long> RoleIdAsync(Tenant tenant, string name) => _host.ReadAsync(db => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == tenant.Id && r.Name == name).Select(r => r.Id).SingleAsync());

    private Task<string[]> RolesOfAsync(User user)
        => _host.ReadAsync(db => db.UserRoles.Where(r => r.UserId == user.Id).OrderBy(r => r.Role!.Name).Select(r => r.Role!.Name).ToArrayAsync());

    private Task SwitchOffAsync(Tenant tenant) => _host.WriteAsync(db => db.Tenants.Where(t => t.Id == tenant.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));

    // ---- who finds an account --------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_unconfirmed_address_finds_nobody_and_makes_nobody()
    {
        int before = await PeopleAsync();

        // Anybody may type this address into their profile there: it neither leads to Alice nor makes somebody new.
        foreach (string address in new[] { $"alice@{TestHost.Domain}", "new@elsewhere.example" })
        {
            ExternalSignInResult result = await SignInAsync("sub-1", address, confirmed: false);
            Assert.Equal(ExternalRefusal.Unconfirmed, result.Refusal);
            Assert.False(result.Succeeded);
            Assert.False(result.Join);
            Assert.Null(result.LinkTo);
        }

        Assert.Equal(before, await PeopleAsync());

        // Confirmed, the first one leads to the question for Alice's password, the second one is somebody new.
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("sub-1", $"alice@{TestHost.Domain}")).LinkTo?.Id);
        Assert.True((await SignInAsync("sub-2", "new@elsewhere.example")).Succeeded);
    }

    [DbFact]
    public async Task An_unproven_name_does_not_get_in_the_way_of_the_owner_of_an_address()
    {
        // Mallory's company has the domain without anybody confirming it, and Mallory a mailbox and an e-mail with the addresses of other people.
        Tenant other = await CreateCompanyAsync("Other");
        Assert.Null(await SaveAsync(_seed.Tenant.Id));
        await AddDomainAsync(other, "elsewhere.example", confirmed: false);
        User mallory = await _host.CreateUserAsync(other.Id, "mallory");
        await _host.WriteAsync(async db =>
        {
            var mailbox = new Mailbox { TenantId = other.Id, OwnerUserId = mallory.Id, Name = "Mallory", Type = MailboxType.Personal };
            mailbox.Aliases.Add(new MailboxAlias { TenantId = other.Id, Address = "nora@elsewhere.example", IsPrimary = true });
            mailbox.Aliases.Add(new MailboxAlias { TenantId = other.Id, Address = "lea@elsewhere.example" });
            db.Mailboxes.Add(mailbox);
            (await db.Users.SingleAsync(u => u.Id == mallory.Id)).SetEmail("zoe@elsewhere.example", null);
        });
        User nora = await _host.CreateUserAsync(_seed.Tenant.Id, "nora");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == nora.Id)).SetEmail("nora@elsewhere.example", DateTime.UtcNow));

        // Nora has confirmed hers: it is asked for her password, not for Mallory's, and it is not "several".
        Assert.Equal(nora.Id, (await SignInAsync("sub-nora", "nora@elsewhere.example")).LinkTo?.Id);

        // Nobody has proven Zoe's: she is not let into Mallory's account, and the log of Mallory's company does not learn who asked.
        int before = await PeopleAsync();
        ExternalSignInResult zoe = await SignInAsync("sub-zoe", "zoe@elsewhere.example");
        Assert.Equal(ExternalRefusal.Exists, zoe.Refusal);
        Assert.Null(zoe.LinkTo);
        Assert.Equal(before, await PeopleAsync());
        ActivityLog line = await _host.ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().SingleAsync(a => a.Message.Contains("zoe@elsewhere.example")));
        Assert.Null(line.TenantId);
        Assert.Null(line.UserId);

        // Lea's is only an address Mallory has written on a mailbox: that keeps nobody from using their own. She is somebody new, not Mallory.
        User lea = (await SignInAsync("sub-lea", "lea@elsewhere.example")).User!;
        Assert.Equal((_seed.Tenant.Id, "lea@elsewhere.example"), (lea.TenantId, lea.Email));
        Assert.Null(await SubjectOfAsync(mallory));
    }

    // ---- which company ---------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_only_company_takes_new_people_by_itself()
    {
        NewPeopleView view = await ViewAsync();
        Assert.Equal((_seed.Tenant.Id, false), (view.CompanyId, view.Nobody));
        Assert.Equal(_seed.Tenant.Id, (await SignInAsync("sub-1", "one@elsewhere.example")).User!.TenantId);

        // Nobody is moved into a company that is switched off.
        await SwitchOffAsync(_seed.Tenant);
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-2", "two@elsewhere.example")).Refusal);
        Assert.Null((await ViewAsync()).CompanyId);
    }

    [DbFact]
    public async Task Two_companies_and_no_choice_turn_new_people_away()
    {
        Tenant other = await CreateCompanyAsync("Other");
        int before = await PeopleAsync();

        ExternalSignInResult result = await SignInAsync("sub-1", "one@elsewhere.example");
        Assert.Equal(ExternalRefusal.NoCompany, result.Refusal);
        Assert.Equal(before, await PeopleAsync());
        NewPeopleView view = await ViewAsync();
        Assert.Equal((null, false), (view.CompanyId, view.Nobody));

        // Chosen: there, and with the role that manages nothing.
        Assert.Null(await SaveAsync(other.Id));
        User one = (await SignInAsync("sub-1", "one@elsewhere.example")).User!;
        Assert.Equal(other.Id, one.TenantId);
        Assert.Equal([TenantService.UserRoleName], await RolesOfAsync(one));
        view = await ViewAsync();
        Assert.Equal((other.Id, false, 1), (view.CompanyId, view.Nobody, view.Connected));

        // Nobody, on purpose.
        Assert.Null(await SaveAsync(null, nobody: true));
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-2", "two@elsewhere.example")).Refusal);
        Assert.True((await ViewAsync()).Nobody);

        // The chosen one is switched off: nobody, and not the only one that is left. Who is there already gets no further, either.
        Assert.Null(await SaveAsync(other.Id));
        await SwitchOffAsync(other);
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-2", "two@elsewhere.example")).Refusal);
        Assert.Equal(ExternalRefusal.Disabled, (await SignInAsync("sub-1", "one@elsewhere.example")).Refusal);
        view = await ViewAsync();
        Assert.Equal((null, false), (view.CompanyId, view.Nobody));
    }

    [DbFact]
    public async Task An_address_of_a_domain_of_one_company_never_ends_in_another()
    {
        Tenant other = await CreateCompanyAsync("Other");
        Assert.Null(await SaveAsync(other.Id));
        TenantInvitation invitation = await InviteAsync(other, $"new@{TestHost.Domain}");

        // example.test belongs to Home: neither the chosen company nor an invitation of another one gets a person with such an address as its own.
        // Whoever was invited reads who can help; whoever was not, that they need an invitation.
        Assert.Equal(ExternalRefusal.ElsewhereFirst, (await SignInAsync("sub-new", $"new@{TestHost.Domain}")).Refusal);
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-nobody", $"nobody@{TestHost.Domain}")).Refusal);
        Assert.False((await JoinAsync(Person("sub-new", $"new@{TestHost.Domain}"), invitation.Id)).Succeeded);

        // Home lets its domain in: there it is. Only a person: the address of a shared mailbox is everybody's who reads it.
        long domainId = await _host.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == TestHost.Domain).Select(d => d.Id).SingleAsync());
        Assert.Null(await SaveAsync(other.Id, false, domainId));
        Assert.Equal(_seed.Tenant.Id, (await SignInAsync("sub-new", $"new@{TestHost.Domain}")).User?.TenantId);
        Assert.Equal(InvitationState.Open, await StateAsync(invitation));
        int before = await PeopleAsync();
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-info", $"info@{TestHost.Domain}")).Refusal);
        Assert.Equal(before, await PeopleAsync());
    }

    [DbFact]
    public async Task Released_domain_invitation_company_and_refusal_in_this_order()
    {
        Tenant other = await CreateCompanyAsync("Other"), third = await CreateCompanyAsync("Third");
        Domain released = await AddDomainAsync(other, "other.example", confirmed: true);
        await AddDomainAsync(other, "waiting.example", confirmed: false);
        Assert.Null(await SaveAsync(third.Id, false, released.Id));
        long administratorAtHome = await RoleIdAsync(_seed.Tenant, TenantService.AdministratorRoleName), administrator = await RoleIdAsync(other, TenantService.AdministratorRoleName);

        // 1. The released domain, whatever invitations say. The one of its own company gives the roles and is answered with it.
        TenantInvitation fromHome = await InviteAsync(_seed.Tenant, "eve@other.example", administratorAtHome), fromOther = await InviteAsync(other, "eve@other.example", administrator);
        User eve = (await SignInAsync("sub-eve", "eve@other.example")).User!;
        Assert.Equal(other.Id, eve.TenantId);
        Assert.Equal([TenantService.AdministratorRoleName], await RolesOfAsync(eve));
        Assert.Equal((InvitationState.Accepted, InvitationState.Open), (await StateAsync(fromOther), await StateAsync(fromHome)));
        Assert.Equal(eve.Id, await _host.ReadAsync(db => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == fromOther.Id).Select(i => i.UserId).SingleAsync()));

        // 2. Invitations: the person chooses, and until then there is nobody. One for somebody else, or a withdrawn one, is none of theirs.
        TenantInvitation first = await InviteAsync(_seed.Tenant, "max@waiting.example", administratorAtHome), second = await InviteAsync(other, "max@waiting.example");
        TenantInvitation forEve = await InviteAsync(_seed.Tenant, "somebody@waiting.example"), withdrawn = await InviteAsync(third, "max@waiting.example");
        await _host.WriteAsync(async db => (await db.TenantInvitations.SingleAsync(i => i.Id == withdrawn.Id)).State = InvitationState.Revoked);
        int before = await PeopleAsync();
        ExternalSignInResult asked = await SignInAsync("sub-max", "max@waiting.example");
        Assert.True(asked.Join);
        Assert.Equal((ExternalRefusal.None, null, null), (asked.Refusal, asked.User, asked.LinkTo));
        Assert.Equal(MembershipService.NoSuchInvitation, (await JoinAsync(Person("sub-max", "max@waiting.example"), forEve.Id)).Error);
        Assert.Equal(MembershipService.NoSuchInvitation, (await JoinAsync(Person("sub-max", "max@waiting.example"), withdrawn.Id)).Error);
        Assert.Equal(ExternalSignInService.TimeIsOver, (await JoinAsync(Person("sub-max", "max@waiting.example", confirmed: false), first.Id)).Error);
        Assert.Equal(before, await PeopleAsync());

        User max = (await JoinAsync(Person("sub-max", "max@waiting.example"), first.Id)).User!;
        Assert.Equal((_seed.Tenant.Id, "max@waiting.example"), (max.TenantId, max.Email));
        Assert.Equal([TenantService.AdministratorRoleName], await RolesOfAsync(max));
        Assert.Equal((InvitationState.Accepted, InvitationState.Open), (await StateAsync(first), await StateAsync(second)));   // the other one is still theirs to accept, as a guest
        Assert.Equal(max.Id, (await SignInAsync("sub-max", "max@waiting.example")).User?.Id);

        // 3. The chosen company, 4. nobody.
        Assert.Equal(third.Id, (await SignInAsync("sub-tim", "tim@waiting.example")).User?.TenantId);
        Assert.Null(await SaveAsync(null, nobody: true, released.Id));
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-uli", "uli@waiting.example")).Refusal);
        Assert.Equal(other.Id, (await SignInAsync("sub-udo", "udo@other.example")).User?.TenantId);
    }

    [DbFact]
    public async Task Two_first_visits_at_once_make_one_person()
    {
        int before = await PeopleAsync();

        ExternalSignInResult[] same = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SignInAsync("sub-twice", "twice@elsewhere.example")));
        Assert.All(same, r => Assert.True(r.Succeeded, r.Error));
        Assert.Single(same.Select(r => r.User!.Id).Distinct());
        Assert.Equal(before + 1, await PeopleAsync());

        // Two people of MatIdentity with one address: the second one is refused, not a second account.
        ExternalSignInResult[] rivals = await Task.WhenAll(SignInAsync("sub-left", "rival@elsewhere.example"), SignInAsync("sub-right", "rival@elsewhere.example"));
        Assert.Single(rivals, r => r.Succeeded);
        Assert.Single(rivals, r => r.Refusal == ExternalRefusal.Taken);
        Assert.Equal(before + 2, await PeopleAsync());
    }

    [DbFact]
    public async Task An_invitation_makes_no_second_account_for_somebody_whose_contact_address_it_is()
    {
        const string address = "jana@mail.example";
        Tenant other = await CreateCompanyAsync("Other");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).ContactEmail = " Jana@Mail.example");
        TenantInvitation here = await InviteAsync(_seed.Tenant, address), there = await InviteAsync(other, address);
        int before = await PeopleAsync();

        Assert.True((await SignInAsync("sub-jana", address)).Join);
        Assert.Equal(ExternalRefusal.Exists, (await JoinAsync(Person("sub-jana", address), here.Id)).Refusal);
        Assert.Equal((before, InvitationState.Open), (await PeopleAsync(), await StateAsync(here)));

        // what stands in a profile of one company keeps nobody out of another one
        Assert.Equal(other.Id, (await JoinAsync(Person("sub-jana", address), there.Id)).User!.TenantId);
    }

    // ---- who decides -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Accepting_in_two_tabs_makes_one_person_and_one_line_in_the_log()
    {
        await CreateCompanyAsync("Other");
        TenantInvitation invitation = await InviteAsync(_seed.Tenant, "lena@elsewhere.example");
        ExternalPerson lena = Person("sub-lena", "lena@elsewhere.example");

        ExternalSignInResult first = await JoinAsync(lena, invitation.Id), second = await JoinAsync(lena, invitation.Id);

        Assert.Equal((true, true), (first.Succeeded, second.Succeeded));
        Assert.Equal(first.User!.Id, second.User!.Id);
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.UserId == first.User.Id && a.Message.Contains("was created at the first sign-in"))));
    }

    [DbFact]
    public async Task Only_a_platform_administrator_releases_a_domain_or_chooses_the_company()
    {
        Tenant other = await CreateCompanyAsync("Other"), closed = await CreateCompanyAsync("Closed");
        Domain mine = await AddDomainAsync(_seed.Tenant, "mine.example", confirmed: false), theirs = await AddDomainAsync(other, "theirs.example", confirmed: false);
        await SwitchOffAsync(closed);
        Domain gone = await AddDomainAsync(closed, "closed.example", confirmed: true);
        User administrator = await _host.CreateUserAsync(_seed.Tenant.Id, "administrator", false, await RoleIdAsync(_seed.Tenant, TenantService.AdministratorRoleName));

        Task<Domain[]> DomainsAsync() => _host.ReadAsync(db => db.Domains.IgnoreQueryFilters().AsNoTracking().Where(d => d.Name.EndsWith(".example")).OrderBy(d => d.Id).ToArrayAsync());
        Task<string?> SettingAsync() => _host.ReadAsync(db => SystemSettings.GetAsync(db, SystemSettings.NewPeopleTenant));

        // An administrator with every right of a company: neither for the domain of another company nor for their own.
        using (IServiceScope scope = _host.ScopeAs(administrator, Permissions.All.ToArray()))
        {
            var service = scope.ServiceProvider.GetRequiredService<NewPeopleService>();
            Assert.Equal(UserService.OnlyPlatform, await service.SaveAsync(_seed.Tenant.Id, false, [mine.Id, theirs.Id]));
            Assert.Null(await service.GetAsync());
        }

        Assert.Equal(MembershipService.CannotBeOpened, await SaveAsync(closed.Id));
        Assert.Equal(MembershipService.CannotBeOpened, await SaveAsync(4711));
        Assert.Equal(MembershipService.CannotBeOpened, await SaveAsync(null));
        Assert.Null(await SettingAsync());
        Assert.All(await DomainsAsync(), d => Assert.False(d.TakesNewPeople));

        // A platform administrator: releasing says as well that the domain belongs to the company.
        Assert.Null(await SaveAsync(other.Id, false, mine.Id, theirs.Id, gone.Id));
        Assert.Equal(other.Id.ToString(), await SettingAsync());
        Domain[] domains = await DomainsAsync();
        Assert.Equal([true, true, false], domains.Select(d => d.TakesNewPeople));
        Assert.All(domains, d => Assert.NotNull(d.VerifiedDate));
        Assert.Equal(_platform.Id, domains[1].UpdateUserId);
        Assert.Equal(
            [("example.test", false), ("mine.example", true), ("theirs.example", true)],
            (await ViewAsync()).Domains.Select(d => (d.Name, d.Released)));
        Assert.Equal(["Home", "Other"], (await ViewAsync()).Companies.Select(c => c.Name));
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.Category == ActivityCategory.System && a.UserId == _platform.Id && a.Message == "Where new people of MatIdentity go was changed")));

        // Taken back: it still belongs to the company.
        Assert.Null(await SaveAsync(other.Id, false, theirs.Id));
        domains = await DomainsAsync();
        Assert.Equal([false, true, false], domains.Select(d => d.TakesNewPeople));
        Assert.NotNull(domains[0].VerifiedDate);
    }

    [DbFact]
    public async Task Checking_the_connection_says_whether_MatIdentity_answers()
    {
        async Task<bool> AnswersAsync()
        {
            using IServiceScope scope = _host.ScopeAs(_platform);
            return await scope.ServiceProvider.GetRequiredService<NewPeopleService>().AnswersAsync();
        }

        Assert.True(await AnswersAsync());
        _identity.Answer = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        Assert.False(await AnswersAsync());
        _identity.Answer = _ => throw new HttpRequestException("refused");
        Assert.False(await AnswersAsync());
        _identity.Answer = async cancel =>
        {
            await Task.Delay(TimeSpan.FromMinutes(1), cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        Assert.False(await AnswersAsync());   // after three seconds
    }

    // ---- the end of a connection -----------------------------------------------------------------------------------------------------------

    /// <summary>A session of the user, as the application sees it from now on (it is in the cache).</summary>
    private async Task<Guid> SessionAsync(User user, bool throughIdentity)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var session = new UserSession
        {
            Token = Guid.NewGuid(), UserId = user.Id, TenantId = user.TenantId, ExpiresDate = DateTime.UtcNow.AddHours(1), LastSeenDate = DateTime.UtcNow,
            IdentityToken = throughIdentity ? "id.token" : null,
        };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync();
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<SignInService>().LoadSnapshotAsync(session.Token, touch: false));
        return session.Token;
    }

    private async Task<bool> IsOpenAsync(Guid token)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<SignInService>().LoadSnapshotAsync(token, touch: false) is not null;
    }

    private Task ConnectAsync(User user, string? subject)
        => _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id)).ExternalSubject = subject);

    private Task<string?> SubjectOfAsync(User user) => _host.ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == user.Id).Select(u => u.ExternalSubject).SingleAsync());

    private async Task<string?> DisconnectAsync(User actor, User user, bool byAdministrator, Guid? keepSession = null, params string[] permissions)
    {
        using IServiceScope scope = _host.ScopeAs(actor, permissions);
        return await scope.ServiceProvider.GetRequiredService<ExternalSignInService>().DisconnectAsync(user.Id, byAdministrator, keepSession);
    }

    [DbFact]
    public async Task Nobody_disconnects_a_guest_a_person_elsewhere_or_a_platform_administrator()
    {
        Tenant other = await CreateCompanyAsync("Other");
        User guest = await _host.CreateUserAsync(other.Id, "guest"), stranger = await _host.CreateUserAsync(other.Id, "stranger");
        await _host.WriteAsync(db => db.TenantMemberships.AddAsync(new TenantMembership { TenantId = _seed.Tenant.Id, UserId = guest.Id }).AsTask());
        User administrator = await _host.CreateUserAsync(_seed.Tenant.Id, "administrator");
        foreach (User user in new[] { guest, stranger, _platform, _seed.Bob })
        {
            await ConnectAsync(user, "sub-" + user.Id);
        }

        string[] all = Permissions.All.ToArray();
        Assert.Equal(UserService.NoSuchPerson, await DisconnectAsync(administrator, guest, true, null, all));
        Assert.Equal(UserService.NoSuchPerson, await DisconnectAsync(administrator, stranger, true, null, all));
        Assert.Equal(UserService.OnlyPlatform, await DisconnectAsync(administrator, _platform, true, null, all));
        Assert.Equal(MembershipService.NotAllowed, await DisconnectAsync(_seed.Alice, _seed.Bob, true));   // without the right to manage people
        Assert.Equal(MembershipService.NotAllowed, await DisconnectAsync(administrator, _seed.Bob, false, null, all));   // that is what Bob himself does
        foreach (User user in new[] { guest, stranger, _platform, _seed.Bob })
        {
            Assert.Equal("sub-" + user.Id, await SubjectOfAsync(user));
        }

        // Somebody of the own company who could not sign in any more afterwards: a password first.
        string hash = (await _host.ReloadAsync(_seed.Bob)).PasswordHash;
        Task SetHashAsync(string value) => _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).PasswordHash = value);
        await SetHashAsync(string.Empty);
        Assert.Equal(ExternalSignInService.PasswordFirst, await DisconnectAsync(administrator, _seed.Bob, true, null, all));
        await SetHashAsync(hash);

        Assert.Null(await DisconnectAsync(administrator, _seed.Bob, true, null, all));
        Assert.Null(await SubjectOfAsync(_seed.Bob));
        Assert.Null(await DisconnectAsync(_platform, _platform, true, null, all));
        Assert.Null(await SubjectOfAsync(_platform));
        Assert.Equal(2, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.Message.EndsWith("was disconnected from MatIdentity."))));
    }

    [DbFact]
    public async Task Disconnecting_ends_the_sessions_at_once()
    {
        await ConnectAsync(_seed.Alice, "sub-alice");
        await ConnectAsync(_seed.Bob, "sub-bob");
        await _host.WriteAsync(db => db.PushSubscriptions.AddRangeAsync(new[] { _seed.Alice, _seed.Bob }.Select(
            u => new PushSubscription { UserId = u.Id, Endpoint = "https://push.example/" + u.Id, P256dh = "key", Auth = "auth", DeviceName = "Phone" })));
        Guid aliceHere = await SessionAsync(_seed.Alice, throughIdentity: true), aliceElsewhere = await SessionAsync(_seed.Alice, throughIdentity: true);
        Guid aliceWithPassword = await SessionAsync(_seed.Alice, throughIdentity: false), bob = await SessionAsync(_seed.Bob, throughIdentity: false);

        // Alice herself, in the first browser: the others that came from MatIdentity are over. The one with her password has nothing to do with it.
        Assert.Null(await DisconnectAsync(_seed.Alice, _seed.Alice, false, aliceHere));
        Assert.Equal((true, false, true), (await IsOpenAsync(aliceHere), await IsOpenAsync(aliceElsewhere), await IsOpenAsync(aliceWithPassword)));
        Assert.Equal(2, await _host.ReadAsync(db => db.UserSessions.CountAsync(s => s.UserId == _seed.Alice.Id)));

        // An administrator does it to Bob because something is wrong: everything of his ends, his telephone included. Nothing of Alice's.
        Assert.Null(await DisconnectAsync(_platform, _seed.Bob, true));
        Assert.False(await IsOpenAsync(bob));
        Assert.True(await IsOpenAsync(aliceHere));
        Assert.Equal([_seed.Alice.Id], await _host.ReadAsync(db => db.PushSubscriptions.Select(p => p.UserId).ToArrayAsync()));

        // MatIdentity opens neither account any more: it is asked for the password again.
        Assert.Equal(_seed.Bob.Id, (await SignInAsync("sub-bob", $"bob@{TestHost.Domain}")).LinkTo?.Id);
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("sub-alice", $"alice@{TestHost.Domain}")).LinkTo?.Id);
    }
}
