using System.Globalization;
using System.Net;
using System.Security.Claims;
using MatMail.Data;
using MatMail.Platform;
using MatMail.Services;
using MatMail.Tests.Support;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MatMail.Tests;

/// <summary>
/// The pages around MatIdentity: connecting and disconnecting the own account, joining a company with an invitation, and what somebody reads who does not
/// come in. The browser goes to MatIdentity with the address the page made, and comes back with what that address carried.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class IdentityConnectTests(IdentityPlatformFactory site) : IClassFixture<IdentityPlatformFactory>
{
    private const string Connect = "/Account/Connect";
    private const string Join = "/Account/Join";

    // ---- connect ---------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Connecting_needs_the_own_session_the_password_and_a_confirmed_address()
    {
        // without a session of one's own there is nothing to connect
        HttpResponseMessage nobody = await SignIn.PostAsync(site.Browser(), "/Account/Login?local=1", Connect + "?handler=Start");
        Assert.Contains("/Account/Login", nobody.Headers.Location!.OriginalString);

        (User person, IdentityBrowser browser) = await SomebodyAsync("connect");
        string profile = await browser.Client.ReadAsync("/Account");
        Assert.Contains("Not connected", profile);
        Assert.Contains("With your password", profile);

        // MatIdentity has not confirmed the address: nothing is kept, and the profile says why
        Uri challenge = await StartAsync(browser);
        Assert.DoesNotContain("prompt", challenge.Query);
        string back = await browser.ReturnFromIdentityAsync(challenge, "sub-connect", "private@connect.example", confirmed: false);
        Assert.Equal("/Account/Connect?refused=unconfirmed", back);
        Assert.False(browser.HasPendingLink);
        Assert.Contains("Your e-mail address is not confirmed at MatIdentity yet.", await browser.Client.ReadAsync(back));

        // nor has it an address to confirm: then that is what is missing
        back = await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-connect", email: null, confirmed: false);
        Assert.Equal("/Account/Connect?refused=noaddress", back);
        Assert.Contains("MatIdentity has no e-mail address of yours. Enter one there.", await browser.Client.ReadAsync(back));

        // another address than the one here is fine: whose it is, they have just shown there
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-connect", "private@connect.example"));
        string page = await browser.Client.ReadAsync(Connect);
        Assert.Contains("Connect the MatIdentity account private@connect.example?", page);
        Assert.DoesNotContain("Your role here is then", page);

        foreach (string password in new[] { string.Empty, "Wrong-Passw0rd!" })
        {
            HttpResponseMessage refused = await PostAsync(browser, "Connect", password);
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains("The password is wrong.", WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()));
            Assert.Null((await site.ReloadAsync(person)).ExternalSubject);
        }

        HttpResponseMessage connected = await PostAsync(browser, "Connect", SitePeople.Password);
        Assert.Equal("/Account", connected.Headers.Location!.OriginalString);
        profile = await browser.Client.ReadAsync("/Account");
        Assert.Contains("Connected with MatIdentity.", profile);
        Assert.Contains("Through MatIdentity or with your password", profile);
        Assert.Equal("sub-connect", (await site.ReloadAsync(person)).ExternalSubject);

        // from now on MatIdentity is a way in
        Assert.Equal("/", await new IdentityBrowser(site).SignInThroughIdentityAsync(Person("sub-connect", "private@connect.example")));
    }

    [DbFact]
    public async Task With_a_second_factor_connecting_needs_the_code_too()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("code");
        byte[] key = await site.EnrolAsync(person);
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-code", person.Email));
        Assert.Contains("name=\"Proof.Code\"", await browser.Client.ReadAsync(Connect));

        HttpResponseMessage refused = await PostAsync(browser, "Connect", SitePeople.Password);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Null((await site.ReloadAsync(person)).ExternalSubject);

        await PostAsync(browser, "Connect", SitePeople.Password, SitePeople.CodeOf(key, 1));
        Assert.Equal("sub-code", (await site.ReloadAsync(person)).ExternalSubject);
    }

    [DbFact]
    public async Task What_the_role_becomes_is_said_before_and_somebody_else_can_be_chosen()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("role");
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-role", person.Email, role: PlatformRoles.TenantAdmin));
        Assert.Contains("Your role here is then: Administrator.", await browser.Client.ReadAsync(Connect));

        // the wrong account of MatIdentity: it has to ask who it is this time
        HttpResponseMessage another = await PostAsync(browser, "Another");
        Assert.Equal("login", QueryHelpers.ParseQuery(another.Headers.Location!.Query)["prompt"].ToString());

        // or not at all
        Assert.Equal("/Account", (await PostAsync(browser, "Cancel")).Headers.Location!.OriginalString);
        Assert.False(browser.HasPendingLink);
        Assert.Null((await site.ReloadAsync(person)).ExternalSubject);
    }

    [DbFact]
    public async Task What_one_person_started_is_not_taken_by_another()
    {
        (User first, IdentityBrowser browser) = await SomebodyAsync("first");
        User second = await site.PersonAsync(await site.CompanyAsync("Second"), "second");
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-first", first.Email));

        // the same browser, another person: the page has nothing for them, and their password connects nobody
        await SignIn.PostAsync(browser.Client, "/Account", "/Account/Logout");
        await SitePeople.SignInAsync(browser.Client, second);
        Assert.Equal("/Account", (await browser.Client.GetAsync(Connect)).Headers.Location!.OriginalString);
        HttpResponseMessage taken = await SignIn.PostAsync(browser.Client, "/Account", Connect + "?handler=Connect", new() { ["Proof.Password"] = SitePeople.Password });
        Assert.Contains(ExternalSignInService.TimeIsOver, await browser.Client.FollowAsync(taken));

        Assert.Null((await site.ReloadAsync(first)).ExternalSubject);
        Assert.Null((await site.ReloadAsync(second)).ExternalSubject);
    }

    [DbFact]
    public async Task Ten_wrong_passwords_lock_the_account_here_too()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("guess");
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-guess", person.Email));
        for (int i = 0; i < 10; i++)
        {
            await PostAsync(browser, "Connect", $"Guess-{i}-Passw0rd!");
        }

        HttpResponseMessage right = await PostAsync(browser, "Connect", SitePeople.Password);
        Assert.Contains(SignInService.LockedMessage, WebUtility.HtmlDecode(await right.Content.ReadAsStringAsync()));
        Assert.Null((await site.ReloadAsync(person)).ExternalSubject);
        Assert.NotNull((await site.ReloadAsync(person)).LockedUntilDate);
    }

    [DbFact]
    public async Task A_typing_mistake_in_the_password_does_not_lose_the_pending_person()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("typo");
        Assert.Equal(Connect, await browser.ReturnFromIdentityAsync(await StartAsync(browser), "sub-typo", person.Email));

        HttpResponseMessage mistake = await PostAsync(browser, "Connect", "Tset-Passw0rd!");
        Assert.Contains("Connect the MatIdentity account", WebUtility.HtmlDecode(await mistake.Content.ReadAsStringAsync()));
        Assert.True(browser.HasPendingLink);

        await PostAsync(browser, "Connect", SitePeople.Password);
        Assert.Equal("sub-typo", (await site.ReloadAsync(person)).ExternalSubject);
        Assert.False(browser.HasPendingLink);
    }

    // ---- disconnect ------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Disconnecting_asks_for_the_password_and_leaves_nobody_without_a_way_in()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("part");
        await site.ChangeAsync(person, u => u.ExternalSubject = "sub-part");
        Assert.Contains("Disconnect from MatIdentity? You then sign in with e-mail and password.", await browser.Client.ReadAsync(Connect));

        await PostAsync(browser, "Disconnect", "Wrong-Passw0rd!");
        Assert.Equal("sub-part", (await site.ReloadAsync(person)).ExternalSubject);

        HttpResponseMessage parted = await PostAsync(browser, "Disconnect", SitePeople.Password);
        Assert.Contains("Disconnected from MatIdentity.", await browser.Client.FollowAsync(parted));
        Assert.Null((await site.ReloadAsync(person)).ExternalSubject);
        Assert.Contains("Not connected", await browser.Client.ReadAsync("/Account"));

        // Whoever has a username and no address reads what they will really sign in with.
        await site.ChangeAsync(person, u => (u.Username, u.ExternalSubject) = ("part-" + u.Id, "sub-part"));
        await site.ChangeAsync(person, u => u.SetEmail(null, null));
        Assert.Contains("You then sign in with username and password.", await browser.Client.ReadAsync(Connect));

        // Whoever has no password would not come in any more: they read what is missing, and a form of their own making changes nothing.
        IdentityBrowser alone = new(site);
        User only = await WithoutPasswordAsync("only", alone);
        string page = await alone.Client.ReadAsync(Connect);
        Assert.Contains(AccountService.NoPasswordHere, page);
        Assert.DoesNotContain("Proof.Password", page);
        await SignIn.PostAsync(alone.Client, "/Account", Connect + "?handler=Disconnect", new() { ["Proof.Password"] = SitePeople.Password });
        Assert.NotNull((await site.ReloadAsync(only)).ExternalSubject);
    }

    [DbFact]
    public async Task Without_a_password_here_a_fresh_sign_in_shows_that_it_is_them()
    {
        IdentityBrowser browser = new(site);
        User person = await WithoutPasswordAsync("fresh", browser);

        // The session began without a word about when: the forms ask for a sign-in, and never for a password there is none of.
        foreach (string address in new[] { "/Account/Email", "/Account/Security" })
        {
            string page = await browser.Client.ReadAsync(address);
            Assert.Equal((address, 1), (address, page.Split(TwoFactorService.SignInAgainMessage).Length - 1));
            Assert.Contains($"href=\"/Account/Login?again=1&returnUrl={Uri.EscapeDataString(address)}\"", page);
            Assert.DoesNotContain("type=\"password\"", page);
        }

        Assert.Contains(AccountService.NoPasswordHere, await browser.Client.ReadAsync("/Account/Password"));
        HttpResponseMessage refused = await SignIn.PostAsync(browser.Client, "/Account/Email", "/Account/Email", new() { ["Input.Email"] = "elsewhere@fresh.example" });
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal(person.Email, (await site.ReloadAsync(person)).Email);

        // MatIdentity says when the person signed in there, in the ID token.
        await site.WorkAsync((_, db) => db.UserSessions.Where(s => s.UserId == person.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.IdentityToken, IdentityToken(DateTimeOffset.UtcNow))));
        Assert.DoesNotContain(TwoFactorService.SignInAgainMessage, await browser.Client.ReadAsync("/Account/Email"));
    }

    /// <summary>The administration asks like the account page does, and the way back from MatIdentity leads to the page of the person.</summary>
    [DbFact]
    public async Task An_administrator_without_a_password_here_signs_in_again_before_they_set_one()
    {
        IdentityBrowser browser = new(site);
        User person = await site.PersonAsync(await site.CompanyAsync("boss"), "boss");
        await site.WorkAsync(async (_, db) =>
        {
            long role = await db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == person.TenantId && r.Name == TenantService.AdministratorRoleName).Select(r => r.Id).SingleAsync();
            db.UserRoles.Add(new UserRole { UserId = person.Id, RoleId = role });
            return await db.SaveChangesAsync();
        });
        await site.ChangeAsync(person, u => (u.ExternalSubject, u.PasswordHash) = ("sub-boss", string.Empty));
        await browser.SignInThroughIdentityAsync(Person("sub-boss", person.Email!));

        string address = $"/Admin/Users/Edit?id={person.Id}";
        async Task<HttpResponseMessage> SaveAsync()
            => await new PageForm(await browser.Client.ReadAsync(address), page: address).With("Input.Password", "Another-Passw0rd!").SendAsync(browser.Client);
        string page = WebUtility.HtmlDecode(await (await SaveAsync()).Content.ReadAsStringAsync());
        Assert.Contains($"href=\"/Account/Login?again=1&returnUrl={Uri.EscapeDataString(address)}\"", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Proof.Password", page);
        Assert.False((await site.ReloadAsync(person)).HasPassword);

        await site.WorkAsync((_, db) => db.UserSessions.Where(s => s.UserId == person.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.IdentityToken, IdentityToken(DateTimeOffset.UtcNow))));
        Assert.Equal(HttpStatusCode.Redirect, (await SaveAsync()).StatusCode);
        Assert.True((await site.ReloadAsync(person)).HasPassword);
    }

    /// <summary>A new person has "must change the password" set; with MatIdentity alone there is none to change, and the gate would never open.</summary>
    [DbFact]
    public async Task Nobody_is_held_before_a_password_they_do_not_have()
    {
        IdentityBrowser browser = new(site);
        User person = await WithoutPasswordAsync("gate", browser);
        await site.ChangeAsync(person, u => u.MustChangePassword = true);
        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync("/Account")).StatusCode);

        // Somebody who has one still changes it first.
        (User other, IdentityBrowser held) = await SomebodyAsync("held");
        await site.ChangeAsync(other, u => u.MustChangePassword = true);
        Assert.Equal("/Account/Password", (await held.Client.GetAsync("/Account")).Headers.Location!.OriginalString);
    }

    // ---- the wrong account -----------------------------------------------------------------------------------------------------------------

    /// <summary>MatIdentity sent somebody whose account waits for its password, and another account signs in: it was going to be connected, and is not.</summary>
    [DbTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whoever_signs_in_instead_reads_that_nothing_was_connected(bool withCode)
    {
        User expected = await site.PersonAsync(await site.CompanyAsync("Expected"), "expected"), instead = await site.PersonAsync(await site.CompanyAsync("Instead"), "instead");
        byte[]? key = withCode ? await site.EnrolAsync(instead) : null;
        var browser = new IdentityBrowser(site);
        string subject = "sub-expected-" + expected.Id;
        Assert.Contains("link=1", await browser.SignInThroughIdentityAsync(Person(subject, expected.Email!)));

        HttpResponseMessage answer = await SitePeople.SignInAsync(browser.Client, instead, "/Account/Login?local=1&link=1");
        if (key is not null)
        {
            Assert.StartsWith("/Account/TwoFactor", answer.Headers.Location!.OriginalString);
            answer = await SignIn.PostAsync(browser.Client, "/Account/TwoFactor", "/Account/TwoFactor", new() { ["Input.Code"] = SitePeople.CodeOf(key, 1) });
        }

        Assert.Contains(SignInPage.BelongsToAnother, await browser.Client.FollowAsync(answer));
        Assert.False(browser.HasPendingLink);
        Assert.Null((await site.ReloadAsync(expected)).ExternalSubject);
        Assert.Null((await site.ReloadAsync(instead)).ExternalSubject);

        // The one it was about is connected, and reads nothing of the kind.
        browser = new IdentityBrowser(site);
        await browser.SignInThroughIdentityAsync(Person(subject, expected.Email!));
        string page = await browser.Client.FollowAsync(await SitePeople.SignInAsync(browser.Client, expected, "/Account/Login?local=1&link=1"));
        Assert.Contains("Connected with MatIdentity.", page);
        Assert.DoesNotContain(SignInPage.BelongsToAnother, page);
        Assert.Equal(subject, (await site.ReloadAsync(expected)).ExternalSubject);
    }

    /// <summary>Whoever signs in once to connect their account reads what they become with it, if MatIdentity decides that.</summary>
    [DbFact]
    public async Task The_sign_in_that_connects_says_the_role_MatIdentity_has_for_the_person()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Told"), "told");
        async Task<string> PageAsync(string? role)
        {
            var browser = new IdentityBrowser(site);
            string page = await browser.Client.ReadAsync(await browser.SignInThroughIdentityAsync(Person("sub-told", person.Email!, role: role)));
            Assert.Contains("There is an account for your address.", page);
            return page;
        }

        Assert.Contains("Your role here is then: Mail only.", await PageAsync(PlatformRoles.User));
        Assert.DoesNotContain("Your role here is then", await PageAsync(null));   // no role came along: nothing changes
        Assert.DoesNotContain("Your role here is then", await PageAsync("something-else"));
    }

    /// <summary>"Use another account" while somebody is signed in: when the other one does not come in at once, the page says who it still is.</summary>
    [DbFact]
    public async Task Another_account_that_does_not_come_in_leaves_no_doubt_who_is_signed_in()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("stays");
        string still = $"You are still signed in as {person.Email}. Sign out first to use another account.";

        // an account here that waits for its password
        User other = await site.PersonAsync(await site.CompanyAsync("Waits"), "waits");
        string back = await browser.SignInThroughIdentityAsync(Person("sub-waits", other.Email!));
        Assert.Contains("link=1", back);
        Assert.Contains(still, await browser.Client.ReadAsync(back));
        Assert.False(browser.HasPendingLink);

        // somebody new with an invitation
        const string email = "newcomer@join.example";
        await site.InviteAsync(await site.CompanyAsync("Inviting"), email);
        back = await browser.SignInThroughIdentityAsync(Person("sub-newcomer", email));
        Assert.Equal(Join, back);
        Assert.Contains(still, await browser.Client.ReadAsync(back));
        Assert.False(browser.HasPendingLink);

        // and nothing of it when nobody else was chosen
        Assert.DoesNotContain("You are still signed in", await browser.Client.ReadAsync("/Account/Login"));
        Assert.DoesNotContain("You are still signed in", await browser.Client.ReadAsync(Join));
    }

    [DbFact]
    public async Task A_code_that_came_too_late_starts_again_on_a_page_that_says_so()
    {
        Tenant company = await site.CompanyAsync("Patience");
        HttpClient browser = site.Browser();
        HttpResponseMessage late = await browser.GetAsync($"/Account/TwoFactor?t={company.Slug}");
        Assert.Equal($"/Account/Login?signedOut=1&t={company.Slug}", late.Headers.Location!.OriginalString);   // not on to MatIdentity, where nobody reads it
        Assert.Contains("The sign-in took too long. Please start again.", await browser.FollowAsync(late));
    }

    // ---- join ------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Nobody_joins_a_company_without_saying_yes()
    {
        Tenant company = await site.CompanyAsync("Joinery");
        const string email = "nora@join.example";
        long invitation = await site.InviteAsync(company, email);
        int people = await CountUsersAsync();
        var browser = new IdentityBrowser(site);

        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-nora", email)));
        string page = await browser.Client.ReadAsync(Join);
        Assert.Contains($"{company.Name} has invited you.", page);
        Assert.Contains("Your role here is then: Mail only.", page);
        Assert.Contains($"{company.Name} will manage your account.", page);
        Assert.Contains(email, page);
        Assert.Equal((people, InvitationState.Open), (await CountUsersAsync(), await StateAsync(invitation)));

        // No: nobody is made, and the page they come to does not lead straight back.
        Assert.Equal("/Account/Login?signedOut=1", (await SignIn.PostAsync(browser.Client, Join, Join + "?handler=Cancel")).Headers.Location!.OriginalString);
        Assert.False(browser.HasPendingLink);
        Assert.Equal((people, InvitationState.Open), (await CountUsersAsync(), await StateAsync(invitation)));
        Assert.Contains("/Account/Login", (await browser.Client.GetAsync(Join)).Headers.Location!.OriginalString);

        // Yes: the account belongs to this company, and they are signed in.
        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-nora", email)));
        HttpResponseMessage joined = await SignIn.PostAsync(browser.Client, Join, Join + "?handler=Accept", new() { ["invitation"] = invitation.ToString(CultureInfo.InvariantCulture) });
        Assert.Equal("/", joined.Headers.Location!.OriginalString);
        Assert.False(browser.HasPendingLink);
        User nora = await site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Email == email));
        Assert.Equal((company.Id, "sub-nora"), (nora.TenantId, nora.ExternalSubject));
        Assert.Equal(InvitationState.Accepted, await StateAsync(invitation));
        string profile = await browser.Client.ReadAsync("/Account");
        Assert.Contains(email, profile);
        Assert.Contains(company.Name, profile);
        Assert.DoesNotContain("sername", profile);
    }

    [DbFact]
    public async Task Several_invitations_are_a_choice_and_the_role_named_is_the_role_given()
    {
        (Tenant north, Tenant south) = (await site.CompanyAsync("North"), await site.CompanyAsync("South"));
        const string email = "nils@join.example";
        (long first, long second) = (await site.InviteAsync(north, email), await site.InviteAsync(south, email));
        var browser = new IdentityBrowser(site);

        // MatIdentity decides the role, whatever the invitation says.
        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-nils", email, PlatformRoles.TenantAdmin)));
        string page = await browser.Client.ReadAsync(Join);
        Assert.Contains("You have 2 invitations.", page);
        Assert.Contains(north.Name, page);
        Assert.Contains(south.Name, page);
        Assert.Contains("Your role here is then: Administrator.", page);
        Assert.DoesNotContain("Mail only", page);

        // The one of somebody else is no choice.
        long foreign = await site.InviteAsync(north, "somebody@join.example");
        HttpResponseMessage refused = await SignIn.PostAsync(browser.Client, Join, Join + "?handler=Accept", new() { ["invitation"] = foreign.ToString(CultureInfo.InvariantCulture) });
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal(InvitationState.Open, await StateAsync(foreign));

        await SignIn.PostAsync(browser.Client, Join, Join + "?handler=Accept", new() { ["invitation"] = second.ToString(CultureInfo.InvariantCulture) });
        User nils = await site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Email == email));
        Assert.Equal(south.Id, nils.TenantId);
        Assert.Contains(TenantService.AdministratorRoleName, await RolesAsync(nils));
        Assert.Equal((InvitationState.Open, InvitationState.Accepted), (await StateAsync(first), await StateAsync(second)));
    }

    /// <summary>MatIdentity gives an administrator both built-in roles: "Administrator, Mail only" would say two things that cannot both be true.</summary>
    [DbFact]
    public async Task Mail_only_is_said_of_nobody_who_may_more()
    {
        RoleLabel user = new(TenantService.UserRoleName, true), administrator = new(TenantService.AdministratorRoleName, true), office = new("Office", false);
        await site.WorkAsync((services, _) =>
        {
            IStringLocalizer l = services.GetRequiredService<IStringLocalizer<SharedResource>>();
            Assert.Equal("Mail only", RoleText.Names([user], l));
            Assert.Equal("Administrator", RoleText.Names([administrator, user], l));
            Assert.Equal("Administrator, Office", RoleText.Names([administrator, user, office], l));
            Assert.Equal(string.Empty, RoleText.Names([], l));
            return Task.FromResult(0);
        });
    }

    [DbFact]
    public async Task An_invitation_as_an_administrator_does_not_beat_the_role_of_MatIdentity()
    {
        Tenant company = await site.CompanyAsync("Modest");
        const string email = "mona@join.example";
        long invitation = await site.InviteAsync(company, email, TenantService.AdministratorRoleName);
        var browser = new IdentityBrowser(site);
        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-mona", email, PlatformRoles.User)));
        string page = await browser.Client.ReadAsync(Join);
        Assert.Contains("Your role here is then: Mail only.", page);
        Assert.DoesNotContain("Administrator", page);

        await SignIn.PostAsync(browser.Client, Join, Join + "?handler=Accept", new() { ["invitation"] = invitation.ToString(CultureInfo.InvariantCulture) });
        User mona = await site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Email == email));
        Assert.Equal([TenantService.UserRoleName], await RolesAsync(mona));
    }

    [DbFact]
    public async Task An_invitation_that_was_taken_back_is_said_and_nobody_is_made()
    {
        Tenant company = await site.CompanyAsync("Late");
        const string email = "late@join.example";
        long invitation = await site.InviteAsync(company, email);
        var browser = new IdentityBrowser(site);
        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-late", email)));
        await browser.Client.GetStringAsync(Join);
        string token = IdentityBrowser.Token(await browser.Client.GetStringAsync(Join));
        await site.WorkAsync((_, db) => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation).ExecuteUpdateAsync(set => set.SetProperty(i => i.State, InvitationState.Revoked)));

        HttpResponseMessage answer = await browser.Client.PostAsync(Join + "?handler=Accept", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["invitation"] = invitation.ToString(CultureInfo.InvariantCulture),
        }));

        Assert.Equal("/Account/Login?refused=nocompany", answer.Headers.Location!.OriginalString);
        Assert.False(await site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == email)));
        Assert.False(browser.HasPendingLink);
    }

    /// <summary>Whoever stands before their invitation while the domain of their address is confirmed for another company must not read that they need one.</summary>
    [DbFact]
    public async Task An_invitation_that_the_company_of_the_address_overtook_says_whom_to_ask()
    {
        (Tenant company, Tenant other) = (await site.CompanyAsync("Invites"), await site.CompanyAsync("Overtakes"));
        string domain = $"d{Guid.NewGuid().ToString("N")[..8]}.example", email = $"early@{domain}";
        await site.InviteAsync(company, email);
        var browser = new IdentityBrowser(site);
        Assert.Equal(Join, await browser.SignInThroughIdentityAsync(Person("sub-early", email)));
        await site.WorkAsync((_, db) =>
        {
            db.Domains.Add(new Domain { TenantId = other.Id, Name = domain, VerifiedDate = DateTime.UtcNow });
            return db.SaveChangesAsync();
        });

        Assert.Equal("/Account/Login?refused=elsewherefirst", (await browser.Client.GetAsync(Join)).Headers.Location!.OriginalString);
        Assert.False(browser.HasPendingLink);
    }

    // ---- turned away -----------------------------------------------------------------------------------------------------------------------

    [DbTheory]
    [InlineData("noaddress", "MatIdentity has no e-mail address of yours. Enter one there.")]
    [InlineData("unconfirmed", "Your e-mail address is not confirmed at MatIdentity yet. Confirm it there.")]
    [InlineData("nocompany", "You do not belong to a company here yet. Ask an administrator for an invitation.")]
    [InlineData("elsewherefirst", "Your e-mail address belongs to another company here. Ask its administrator to add you.")]
    [InlineData("disabled", "Your account is not active here. Ask your administrator.")]
    [InlineData("several", "Several accounts belong to your address. An administrator has to sort this out.")]
    [InlineData("taken", "Your account is connected with another person of MatIdentity. An administrator can disconnect it.")]
    [InlineData("exists", "There is an account with your e-mail address here. Sign in with the password and connect it in your profile.")]
    [InlineData("nopassword", "You have no password here yet. An administrator can give you one.")]
    [InlineData("notusable", "The sign-in through MatIdentity did not work.")]
    public async Task Somebody_turned_away_reads_why_and_is_not_sent_round_in_circles(string code, string sentence)
    {
        // The page stands still and says it, and "Use another account" has MatIdentity ask: it would send the same person again.
        string page = await site.Browser().ReadAsync("/Account/Login?refused=" + code);
        Assert.Contains(sentence, page);
        Assert.Contains("href=\"/Account/Login?again=1\"", page);
        Assert.Contains("Use another account", page);
        Assert.Contains("Sign in with a password", page);
        Assert.Equal(code == "exists", page.Contains("If this is not your account, ask the administrator of this server."));

        HttpResponseMessage again = await site.Browser().GetAsync("/Account/Login?again=1");
        Assert.Equal("login", QueryHelpers.ParseQuery(again.Headers.Location!.Query)["prompt"].ToString());
    }

    [DbFact]
    public async Task An_address_somebody_made_up_shows_no_sentence()
    {
        HttpResponseMessage answer = await site.Browser().GetAsync("/Account/Login?refused=none");
        Assert.StartsWith(IdentityPlatformFactory.Authority, answer.Headers.Location!.OriginalString);
        Assert.StartsWith(IdentityPlatformFactory.Authority, (await site.Browser().GetAsync("/Account/Login?refused=somebody")).Headers.Location!.OriginalString);
    }

    [DbFact]
    public async Task The_company_and_the_page_somebody_wanted_survive_the_way_through_MatIdentity()
    {
        Tenant company = await site.CompanyAsync("Harbour");
        string start = $"/Account/Login?t={company.Slug}&returnUrl=%2FMail";
        var browser = new IdentityBrowser(site);

        // turned away: still the page of the company
        string back = await browser.ReturnFromIdentityAsync((await browser.Client.GetAsync(start)).Headers.Location!, "sub-harbour", "nobody@harbour.example");
        Assert.Equal($"/Account/Login?refused=nocompany&t={company.Slug}&returnUrl=%2FMail", back);
        string page = await browser.Client.ReadAsync(back);
        Assert.Contains(company.Name, page);
        Assert.Contains($"href=\"/Account/Login?again=1&t={company.Slug}&returnUrl=%2FMail\"", page);

        // somebody of another company: they are in, at home, and read that it is none of theirs
        User stranger = await site.PersonAsync(await site.CompanyAsync("Elsewhere"), "stranger");
        await site.ChangeAsync(stranger, u => u.ExternalSubject = "sub-stranger");
        back = await browser.ReturnFromIdentityAsync((await browser.Client.GetAsync($"/Account/Login?t={company.Slug}&returnUrl=%2FAccount")).Headers.Location!, "sub-stranger", stranger.Email);
        Assert.Contains($"You do not belong to {company.Name}.", await browser.Client.ReadAsync(back));

        // somebody of the company: straight to the page, in this company
        User member = await site.PersonAsync(company, "member");
        await site.ChangeAsync(member, u => u.ExternalSubject = "sub-member");
        var other = new IdentityBrowser(site);
        back = await other.ReturnFromIdentityAsync((await other.Client.GetAsync($"/Account/Login?t={company.Slug}&returnUrl=%2FAccount")).Headers.Location!, "sub-member", member.Email);
        Assert.Equal("/Account", back);
    }

    /// <summary>The browser is sent on by a header, and a header takes no letters like ü: the right password would have ended at an error page.</summary>
    [DbFact]
    public async Task The_page_somebody_wanted_may_have_any_letters()
    {
        const string wanted = "/Account/../Mail?q=grün#日", escaped = "/Mail?q=gr%C3%BCn#%E6%97%A5";   // and dots, which a browser takes out before it asks
        string query = "returnUrl=" + Uri.EscapeDataString(wanted);
        User person = await site.PersonAsync(await site.CompanyAsync("Letters"), "letters"), coded = await site.PersonAsync(await site.CompanyAsync("Letters"), "coded");

        HttpClient browser = site.Browser();
        string To(HttpResponseMessage answer) => answer.Headers.Location!.OriginalString;
        Assert.Equal(escaped, To(await SitePeople.SignInAsync(browser, person, "/Account/Login?local=1&" + query)));
        Assert.Equal(escaped, To(await browser.GetAsync("/Account/Login?" + query)));
        Assert.Equal(escaped, To(await SignIn.PostAsync(browser, "/Account", "/Account/Language", new() { ["culture"] = "en-US", ["returnUrl"] = wanted })));
        foreach (string elsewhere in new[] { "//elsewhere.example/ü", "/.//elsewhere.example", "/Account/..//elsewhere.example", "/\\elsewhere.example", "https://elsewhere.example/" })
        {
            Assert.Equal((elsewhere, "/"), (elsewhere, To(await SignIn.PostAsync(browser, "/Account", "/Account/Language", new() { ["culture"] = "en-US", ["returnUrl"] = elsewhere }))));
        }

        byte[] key = await site.EnrolAsync(coded);
        browser = site.Browser();
        await SitePeople.SignInAsync(browser, coded, "/Account/Login?local=1&" + query);
        Assert.Equal(escaped, To(await SignIn.PostAsync(browser, "/Account/TwoFactor", "/Account/TwoFactor", new() { ["Input.Code"] = SitePeople.CodeOf(key, 1) })));

        await site.ChangeAsync(person, u => u.ExternalSubject = "sub-letters");
        var there = new IdentityBrowser(site);
        Assert.Equal(escaped, await there.ReturnFromIdentityAsync((await there.Client.GetAsync("/Account/Login?" + query)).Headers.Location!, "sub-letters", person.Email));
    }

    /// <summary>The server of the tests takes any header, the real one refuses these letters: so the cookie must not write the address at all.</summary>
    [Fact]
    public async Task The_cookie_leaves_the_way_back_to_the_page()
    {
        await using ServiceProvider services = new ServiceCollection().AddLogging().AddScoped<SessionCookieEvents>()
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o => (o.LoginPath, o.LogoutPath, o.EventsType) = ("/Account/Login", "/Account/Logout", typeof(SessionCookieEvents)))
            .Services.BuildServiceProvider();

        HttpContext signIn = At("/Account/Login"), signOut = At("/Account/Logout");
        await signIn.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity("test")));
        await signOut.SignOutAsync();
        Assert.Contains("Cookies=", signIn.Response.Headers.SetCookie.ToString());
        Assert.False(signIn.Response.Headers.ContainsKey("Location"));
        Assert.False(signOut.Response.Headers.ContainsKey("Location"));

        HttpContext At(string path)
            => new DefaultHttpContext { RequestServices = services, Request = { Path = path, QueryString = QueryString.Create("returnUrl", "/Mail?q=grün") } };
    }

    [DbFact]
    public async Task Signing_in_again_asks_there_also_somebody_who_is_signed_in()
    {
        (_, IdentityBrowser browser) = await SomebodyAsync("again");
        HttpResponseMessage plain = await browser.Client.GetAsync("/Account/Login?returnUrl=%2FAccount");
        Assert.Equal("/Account", plain.Headers.Location!.OriginalString);

        HttpResponseMessage again = await browser.Client.GetAsync("/Account/Login?again=1&returnUrl=%2FAccount%2FEmail");
        Assert.StartsWith(IdentityPlatformFactory.Authority, again.Headers.Location!.OriginalString);
        Assert.Equal("login", QueryHelpers.ParseQuery(again.Headers.Location.Query)["prompt"].ToString());

        // They stay signed in when MatIdentity turns them away.
        Assert.Contains("The sign-in through MatIdentity did not work.", await browser.Client.ReadAsync("/Account/Login?refused=notusable"));
        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync("/Account")).StatusCode);
    }

    /// <summary>The code is asked for again, too, and the gate of a password that has to be changed lets them through to it. They work on where they were.</summary>
    [DbTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Signing_in_again_ends_where_they_came_from_with_the_company_that_was_open(bool withCode, bool heldBack)
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("stay");
        Tenant second = await site.CompanyAsync("Second");
        await site.JoinAsync(person, second);
        string subject = $"sub-stay-{withCode}-{heldBack}", wanted = heldBack ? "/Account/Password" : "/Account/Email";
        byte[]? key = withCode ? await site.EnrolAsync(person) : null;
        await SignIn.PostAsync(browser.Client, "/Account", "/Account/SwitchTenant", new() { ["tenantId"] = second.Id.ToString(CultureInfo.InvariantCulture), ["returnUrl"] = "/Account" });
        await site.ChangeAsync(person, u => (u.ExternalSubject, u.MustChangePassword) = (subject, heldBack));
        Assert.Equal(heldBack ? "/Account/Password" : "/", (await browser.Client.GetAsync("/Account/TwoFactor")).Headers.Location!.OriginalString);   // nothing to do there yet

        HttpResponseMessage again = await browser.Client.GetAsync("/Account/Login?again=1&returnUrl=" + Uri.EscapeDataString(wanted));
        string back = await browser.ReturnFromIdentityAsync(again.Headers.Location!, subject, person.Email);
        if (key is not null)
        {
            Assert.Equal("/Account/TwoFactor", back);
            HttpResponseMessage coded = await SignIn.PostAsync(browser.Client, back, back, new() { ["Input.Code"] = SitePeople.CodeOf(key, 1) });
            back = coded.Headers.Location!.OriginalString;
        }

        Assert.Equal(wanted, back);
        Assert.Equal((2, second.Id), await SessionsAsync(person));
        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync(wanted)).StatusCode);
    }

    [DbFact]
    public async Task Another_account_that_signs_in_again_starts_at_home()
    {
        (User person, IdentityBrowser browser) = await SomebodyAsync("first");
        User other = await site.PersonAsync(await site.CompanyAsync("Their own"), "other");
        await site.JoinAsync(other, await site.WorkAsync((_, db) => db.Tenants.AsNoTracking().SingleAsync(t => t.Id == person.TenantId)));
        await site.ChangeAsync(other, u => u.ExternalSubject = "sub-other-again");

        HttpResponseMessage again = await browser.Client.GetAsync("/Account/Login?again=1");
        Assert.Equal("/", await browser.ReturnFromIdentityAsync(again.Headers.Location!, "sub-other-again", other.Email));
        Assert.Equal((1, other.TenantId), await SessionsAsync(other));
    }

    [DbFact]
    public async Task What_became_of_the_connection_does_not_hide_that_a_recovery_code_is_gone()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Recovery"), "recovery");
        (_, IReadOnlyList<string> codes) = await site.EnrolWithRecoveryAsync(person);
        var browser = new IdentityBrowser(site);
        await browser.SignInThroughIdentityAsync(Person("sub-recovery", person.Email!));
        await SitePeople.SignInAsync(browser.Client, person, "/Account/Login?local=1&link=1&returnUrl=%2FAccount");

        HttpResponseMessage signedIn = await SignIn.PostAsync(browser.Client, "/Account/TwoFactor", "/Account/TwoFactor", new() { ["Input.Code"] = codes[0] });
        Assert.Contains("Connected with MatIdentity. You signed in with a recovery code. Recovery codes left: 9.", await browser.Client.FollowAsync(signedIn));
    }

    // ---- what the tests stand on -----------------------------------------------------------------------------------------------------------

    /// <summary>How many sessions somebody has, and the company the newest one works in.</summary>
    private Task<(int Count, long Open)> SessionsAsync(User person) => site.WorkAsync(async (_, db) =>
    {
        List<long> open = await db.UserSessions.Where(s => s.UserId == person.Id).OrderBy(s => s.Id).Select(s => s.TenantId).ToListAsync();
        return (open.Count, open[^1]);
    });

    /// <summary>Somebody with an address and a password, signed in with it.</summary>
    private async Task<(User Person, IdentityBrowser Browser)> SomebodyAsync(string name)
    {
        User person = await site.PersonAsync(await site.CompanyAsync(name), name);
        var browser = new IdentityBrowser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await SitePeople.SignInAsync(browser.Client, person)).StatusCode);
        return (person, browser);
    }

    /// <summary>Somebody whom MatIdentity signs in and who has no password here.</summary>
    private async Task<User> WithoutPasswordAsync(string name, IdentityBrowser browser)
    {
        User person = await site.PersonAsync(await site.CompanyAsync(name), name);
        await site.ChangeAsync(person, u => (u.ExternalSubject, u.PasswordHash) = ("sub-" + name, string.Empty));
        Assert.Equal("/", await browser.SignInThroughIdentityAsync(Person("sub-" + name, person.Email!)));
        return await site.ReloadAsync(person);
    }

    /// <summary>"Connect" in the profile: the address of MatIdentity the browser is sent to.</summary>
    private static async Task<Uri> StartAsync(IdentityBrowser browser)
    {
        HttpResponseMessage answer = await SignIn.PostAsync(browser.Client, "/Account", Connect + "?handler=Start");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.StartsWith(IdentityPlatformFactory.Authority, answer.Headers.Location!.OriginalString);
        return answer.Headers.Location;
    }

    private static Task<HttpResponseMessage> PostAsync(IdentityBrowser browser, string handler, string password = "", string code = "")
        => SignIn.PostAsync(browser.Client, Connect, $"{Connect}?handler={handler}", new() { ["Proof.Password"] = password, ["Proof.Code"] = code });

    private static MatIdentityPerson Person(string subject, string email, string? role = null)
        => new(subject, email, subject, null, role, null, new System.Security.Claims.ClaimsPrincipal()) { SessionId = subject + ".sid", EmailVerified = true };

    /// <summary>An ID token as MatIdentity sends it; its signature was checked at the sign-in.</summary>
    private static string IdentityToken(DateTimeOffset authenticated) => string.Join('.',
        Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode("""{"alg":"RS256","typ":"JWT"}"""),
        Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode($$"""{"sub":"x","auth_time":{{authenticated.ToUnixTimeSeconds()}}}"""),
        "c2lnbmF0dXJl");

    private Task<List<string>> RolesAsync(User person)
        => site.WorkAsync((_, db) => db.UserRoles.IgnoreQueryFilters().Where(r => r.UserId == person.Id).Select(r => r.Role!.Name).ToListAsync());

    private Task<int> CountUsersAsync() => site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().CountAsync());

    private Task<InvitationState> StateAsync(long invitation)
        => site.WorkAsync((_, db) => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation).Select(i => i.State).SingleAsync());
}
