using MatMail.Services;
using Microsoft.AspNetCore.Http;

namespace MatMail.Tests;

/// <summary>What the name of the tenant and its switcher read about the session (<see cref="CurrentUser"/>).</summary>
public class CurrentUserTests
{
    private static readonly RoleLabel Administrator = new(TenantService.AdministratorRoleName, true);
    private static readonly CompanyChoice Home = new(1, "Home", true, "jana@example.test", [Administrator]);
    private static readonly CompanyChoice Other = new(2, "Other", false, null, []);

    [Fact]
    public void Acting_as_somebody_else_shows_no_companies_of_the_person_at_the_browser()
    {
        CurrentUser current = AtTheBrowser(Session() with { Companies = [Home, Other], OpenInvitations = 2, IsGuest = true, HasMailbox = true, TenantId = 2 });
        Assert.Equal(("jana@example.test", 2, 2, "Home", true, true, true), (current.Email, current.Companies.Count, current.OpenInvitations, current.HomeTenantName, current.IsGuest, current.HasMailbox, current.HasSeveralCompanies));
        Assert.Equal([Administrator], current.Roles);

        // the delivery of a message, a preview for a colleague: the same request, somebody else
        current.RunAs(7, 1, isSystemAdmin: true, Permissions.All, "Somebody");

        Assert.Equal((null, 0, 0, null, false, false), (current.Email, current.Companies.Count, current.OpenInvitations, current.HomeTenantName, current.IsGuest, current.HasMailbox));
        Assert.Empty(current.Roles);
        Assert.False(current.HasSeveralCompanies);
        Assert.False(current.IsInForeignCompany);
    }

    [Fact]
    public void Without_a_session_there_is_nothing_to_show()
    {
        foreach (CurrentUser current in new[] { new CurrentUser(null), new CurrentUser(new HttpContextAccessor()), new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }) })
        {
            Assert.Empty(current.Companies);
            Assert.Empty(current.Roles);
            Assert.False(current.HasSeveralCompanies);
            Assert.False(current.IsInForeignCompany);
        }
    }

    [Theory]
    [InlineData(false, 1, 0, 1, false)]     // one company, nothing to choose
    [InlineData(false, 2, 0, 1, true)]
    [InlineData(true, 1, 0, 1, false)]      // a platform administrator, and no other company in the installation
    [InlineData(true, 1, 1, 1, true)]       // one they may open as such
    [InlineData(true, 1, 0, 2, true)]       // in a company they do not belong to, which is switched off: there is the way home
    public void There_are_several_companies_when_there_is_one_to_change_to(bool platform, int companies, int others, long open, bool expected)
    {
        SessionSnapshot session = Session() with { IsSystemAdmin = platform, Companies = companies == 1 ? [Home] : [Home, Other], OtherCompanies = Foreign(others), TenantId = open, OpenInvitations = 1 };
        Assert.Equal(expected, AtTheBrowser(session).HasSeveralCompanies);
    }

    /// <summary>The companies a platform administrator does not belong to stand below their own ones and say so, as long as the popup has room for all.</summary>
    [Theory]
    [InlineData(0, false, 1)]
    [InlineData(ShellCompanies.ShownAtOnce - 1, false, ShellCompanies.ShownAtOnce)]
    [InlineData(ShellCompanies.ShownAtOnce, true, 1)]     // too many: the list of the platform has them
    public void The_switcher_has_the_companies_of_others_for_a_platform_administrator_while_they_are_few(int others, bool more, int listed)
    {
        SessionSnapshot home = Session() with { IsSystemAdmin = true, OtherCompanies = Foreign(others) };
        ShellCompanies shell = Shell(home);
        IReadOnlyList<ShellCompany> choices = shell.Choices();
        Assert.Equal((others > 0, more, listed), (shell.HasSwitch, shell.HasMore, choices.Count));
        Assert.Equal(new ShellCompany(1, "Home", "jana@example.test", true, "/Mail"), choices[0]);
        Assert.All(choices.Skip(1), c => Assert.Equal(("As platform administrator", false, "/Admin"), (c.Line, c.IsOpen, c.ReturnUrl)));   // there is something to administer, not mail to read
    }

    [Fact]
    public void The_company_of_others_that_is_open_is_marked_where_it_stands_and_never_missing()
    {
        SessionSnapshot inside = Session() with { IsSystemAdmin = true, OtherCompanies = Foreign(3), TenantId = 11, TenantName = "Foreign 11" };
        Assert.Equal([(1L, false), (10L, false), (11L, true), (12L, false)], Shell(inside).Choices().Select(c => (c.Id, c.IsOpen)));

        // too many to list them, or switched off and therefore none of the list: below the own ones
        foreach (SessionSnapshot alone in new[] { inside with { OtherCompanies = Foreign(ShellCompanies.ShownAtOnce + 1) }, inside with { OtherCompanies = [] } })
        {
            Assert.Equal([(1L, "Home", false), (11L, "Foreign 11", true)], Shell(alone).Choices().Select(c => (c.Id, c.Name, c.IsOpen)));
        }
    }

    [Theory]
    [InlineData(true, 1, false, false)]  // at home
    [InlineData(true, 2, false, true)]
    [InlineData(true, 2, true, false)]   // a member there
    [InlineData(false, 2, true, false)]
    public void Only_a_platform_administrator_who_does_not_belong_there_is_in_a_foreign_company(bool platform, long open, bool guest, bool expected)
        => Assert.Equal(expected, AtTheBrowser(Session() with { IsSystemAdmin = platform, TenantId = open, IsGuest = guest }).IsInForeignCompany);

    private static SessionSnapshot Session() => new(
        5, 1, "Home", 1, "jana@example.test", "Jana Example", false, false, [], null, null, null, null, null, null, true, DateTime.UtcNow.AddDays(1), false, false,
        Email: "jana@example.test", HomeTenantName: "Home", Roles: [Administrator], Companies: [Home]);

    private static CompanyChoice[] Foreign(int count) => [.. Enumerable.Range(10, count).Select(id => new CompanyChoice(id, $"Foreign {id}", false, null, []))];

    /// <summary>A request the way the cookie leaves it: the principal and the rest of the session.</summary>
    private static HttpContextAccessor Request(SessionSnapshot session)
    {
        var http = new DefaultHttpContext { User = SignInService.BuildPrincipal(session, Guid.NewGuid()) };
        CurrentUser.Remember(http, session);
        return new HttpContextAccessor { HttpContext = http };
    }

    private static CurrentUser AtTheBrowser(SessionSnapshot session) => new(Request(session));

    private static ShellCompanies Shell(SessionSnapshot session)
    {
        HttpContextAccessor request = Request(session);
        return new ShellCompanies(new CurrentUser(request), request, new ToolkitTests.EchoLocalizer());
    }
}
