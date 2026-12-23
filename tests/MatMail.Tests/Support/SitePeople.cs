using System.Globalization;
using System.Net;
using MatMail.Data;
using MatMail.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests.Support;

/// <summary>Companies, people and invitations of a test in the whole application (<see cref="PlatformFactory"/>), each with a name of its own.</summary>
internal static class SitePeople
{
    /// <summary>The password of everybody made here.</summary>
    public const string Password = PlatformFactory.AdminPassword;

    /// <summary>Something done as the system, in a scope of its own.</summary>
    public static async Task<T> WorkAsync<T>(this PlatformFactory site, Func<IServiceProvider, MatMailDbContext, Task<T>> work)
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    /// <summary>A company with a sign-in page of its own (/t/name).</summary>
    public static Task<Tenant> CompanyAsync(this PlatformFactory site, string name) => site.WorkAsync(async (services, db) =>
    {
        string own = $"{name} {Guid.NewGuid().ToString("N")[..8]}", slug = own.ToLowerInvariant().Replace(' ', '-');
        (Tenant? company, string? error) = await services.GetRequiredService<TenantService>().CreateAsync(own, null);
        Assert.Null(error);
        await db.Tenants.Where(t => t.Id == company!.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.Slug, slug));
        return await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == company!.Id);
    });

    /// <summary>Somebody with the role "Mail only" and an address they have confirmed.</summary>
    /// <param name="withUsername">Signs in with a username, too; what the page of a new person never asks for.</param>
    /// <param name="withMailbox">A mailbox with the address of the account; its domain belongs to the company then.</param>
    public static Task<User> PersonAsync(this PlatformFactory site, Tenant home, string name, bool withUsername = false, bool withMailbox = false) => site.WorkAsync(async (services, db) =>
    {
        string own = $"{name}-{Guid.NewGuid().ToString("N")[..8]}", address = $"{own}@{own}.example.org";
        if (withMailbox)
        {
            db.Domains.Add(DomainService.New(home.Id, $"{own}.example.org", confirmed: true));
            await db.SaveChangesAsync();
        }

        (User? user, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput
            {
                Username = withUsername ? own : null, Email = address, DisplayName = name, Password = Password,
                RoleIds = [await RoleAsync(db, home.Id)], CreateMailbox = withMailbox,
            },
            home.Id);
        Assert.Null(error);
        user!.SetEmail(address, DateTime.UtcNow);
        await db.SaveChangesAsync();
        return user;
    });

    public static Task<long> InviteAsync(this PlatformFactory site, Tenant company, string address, string role = TenantService.UserRoleName) => site.WorkAsync(async (services, db) =>
    {
        long[] roles = [await RoleAsync(db, company.Id, role)];
        var invitation = new TenantInvitation { TenantId = company.Id, Identifier = address, RoleIds = roles, ExpiresDate = DateTime.UtcNow.AddDays(7) };
        db.TenantInvitations.Add(invitation);
        await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().Clear();
        return invitation.Id;
    });

    /// <summary>The person works in this company, too.</summary>
    public static Task<int> JoinAsync(this PlatformFactory site, User person, Tenant company) => site.WorkAsync(async (services, db) =>
    {
        db.TenantMemberships.Add(new TenantMembership { TenantId = company.Id, UserId = person.Id });
        db.UserRoles.Add(new UserRole { UserId = person.Id, RoleId = await RoleAsync(db, company.Id) });
        int saved = await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
        return saved;
    });

    /// <summary>Changes an account behind the back of the application.</summary>
    public static Task<int> ChangeAsync(this PlatformFactory site, User person, Action<User> change) => site.WorkAsync(async (services, db) =>
    {
        change(await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == person.Id));
        int saved = await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
        return saved;
    });

    public static Task<User> ReloadAsync(this PlatformFactory site, User person)
        => site.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == person.Id));

    /// <summary>Turns the second factor on; the key gives the codes (<see cref="CodeOf"/>). The browser the person signed in with last stays signed in.</summary>
    public static async Task<byte[]> EnrolAsync(this PlatformFactory site, User person) => (await site.EnrolWithRecoveryAsync(person)).Key;

    /// <summary>The same, with the recovery codes.</summary>
    public static Task<(byte[] Key, IReadOnlyList<string> Codes)> EnrolWithRecoveryAsync(this PlatformFactory site, User person) => site.WorkAsync(async (services, db) =>
    {
        var twoFactor = services.GetRequiredService<TwoFactorService>();
        (string? error, string? secret) = await twoFactor.BeginEnrolmentAsync(person.Id);
        Assert.Null(error);
        Assert.True(Base32.TryDecode(secret, out byte[] key));
        Guid session = await db.UserSessions.Where(s => s.UserId == person.Id).OrderByDescending(s => s.Id).Select(s => s.Token).FirstOrDefaultAsync();
        (error, IReadOnlyList<string> codes) = await twoFactor.ConfirmEnrolmentAsync(person.Id, CodeOf(key), session, "127.0.0.1");
        Assert.Null(error);
        return (key, codes);
    });

    /// <summary>A code of the authenticator app; every code counts once, so a second one in the same half minute is the next (<paramref name="later"/>).</summary>
    public static string CodeOf(byte[] key, int later = 0) => Totp.Compute(key, Totp.StepOf(DateTimeOffset.UtcNow) + later);

    /// <summary>A browser in which the person has signed in with their password.</summary>
    public static async Task<HttpClient> SignedInAsync(this PlatformFactory site, User person)
    {
        HttpClient browser = site.Browser();
        HttpResponseMessage answer = await SignInAsync(browser, person);
        Assert.Equal((HttpStatusCode.Redirect, "/"), (answer.StatusCode, answer.Headers.Location!.OriginalString));
        return browser;
    }

    public static Task<HttpResponseMessage> SignInAsync(HttpClient browser, User person, string page = "/Account/Login?local=1", string password = Password)
        => SignIn.PostAsync(browser, page, page, new() { ["Input.LoginName"] = person.Email ?? person.Username!, ["Input.Password"] = password });

    /// <summary>Follows an answer that sends the browser on, and gives the text of the page at the end.</summary>
    public static async Task<string> FollowAsync(this HttpClient browser, HttpResponseMessage answer)
    {
        for (int i = 0; i < 5 && answer.StatusCode == HttpStatusCode.Redirect; i++)
        {
            answer = await browser.GetAsync(answer.Headers.Location);
        }

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());
    }

    /// <summary>The page as it reads: the entities of its texts resolved.</summary>
    public static async Task<string> ReadAsync(this HttpClient browser, string address) => await browser.FollowAsync(await browser.GetAsync(address));

    private static Task<long> RoleAsync(MatMailDbContext db, long company, string role = TenantService.UserRoleName)
        => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company && r.Name == role).Select(r => r.Id).SingleAsync();
}
