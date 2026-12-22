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
        Assert.Equal(("jana@example.test", 2, 2, "Home", true, true, true), (current.Email, current.Companies.Count, current.OpenInvitations, current.HomeTenantName, current.IsGuest, current.HasMailbox, current.HasCompanySwitch));
        Assert.Equal([Administrator], current.Roles);

        // the delivery of a message, a preview for a colleague: the same request, somebody else
        current.RunAs(7, 1, isSystemAdmin: true, Permissions.All, "Somebody");

        Assert.Equal((null, 0, 0, null, false, false), (current.Email, current.Companies.Count, current.OpenInvitations, current.HomeTenantName, current.IsGuest, current.HasMailbox));
        Assert.Empty(current.Roles);
        Assert.False(current.HasCompanySwitch);
        Assert.False(current.IsInForeignCompany);
    }

    [Fact]
    public void Without_a_session_there_is_nothing_to_show()
    {
        foreach (CurrentUser current in new[] { new CurrentUser(null), new CurrentUser(new HttpContextAccessor()), new CurrentUser(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }) })
        {
            Assert.Empty(current.Companies);
            Assert.Empty(current.Roles);
            Assert.False(current.HasCompanySwitch);
            Assert.False(current.IsInForeignCompany);
        }
    }

    [Theory]
    [InlineData(false, 1, 0, false)]     // one company, nothing to choose
    [InlineData(false, 2, 0, true)]
    [InlineData(false, 1, 1, true)]      // an invitation to answer
    [InlineData(true, 1, 0, true)]       // every company of the platform
    public void The_switch_is_there_when_there_is_something_to_choose(bool platform, int companies, int invitations, bool expected)
    {
        SessionSnapshot session = Session() with { IsSystemAdmin = platform, Companies = companies == 1 ? [Home] : [Home, Other], OpenInvitations = invitations };
        Assert.Equal(expected, AtTheBrowser(session).HasCompanySwitch);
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

    /// <summary>A request the way the cookie leaves it: the principal and the rest of the session.</summary>
    private static CurrentUser AtTheBrowser(SessionSnapshot session)
    {
        var http = new DefaultHttpContext { User = SignInService.BuildPrincipal(session, Guid.NewGuid()) };
        CurrentUser.Remember(http, session);
        return new CurrentUser(new HttpContextAccessor { HttpContext = http });
    }
}
