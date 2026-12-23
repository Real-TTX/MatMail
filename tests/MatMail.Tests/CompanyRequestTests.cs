using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatMail.Api;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The web client says with every request which company its page shows. A session has one company open for all windows: a page that still shows another one
/// is refused, so that nothing is read from or written into the wrong one.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class CompanyRequestTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string Login = "two-companies";
    private const string FirstAddress = "nina@first-company.example";
    private const string SecondAddress = "nina@second-company.example";

    private sealed record Place(long First, long Second, long Stranger, long UserId, long FirstMailbox, long SecondMailbox);

    /// <summary>Somebody at home in the first company, with an own mailbox in both; a third company they have nothing to do with.</summary>
    private async Task<Place> SeedAsync()
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        long first = await db.Tenants.OrderBy(t => t.Id).Select(t => t.Id).FirstAsync();

        if (!await db.Tenants.AnyAsync(t => t.Name == "Second company"))
        {
            var tenants = scope.ServiceProvider.GetRequiredService<TenantService>();
            Tenant second = (await tenants.CreateAsync("Second company", null)).Tenant!;
            await tenants.CreateAsync("Strange company", null);

            (User? user, string? error) = await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
                new UserInput { Username = Login, DisplayName = "Nina Test", Password = PlatformFactory.AdminPassword, RoleIds = [await UserRoleAsync(db, first)], CreateMailbox = false }, first);
            Assert.Null(error);
            db.TenantMemberships.Add(new TenantMembership { TenantId = second.Id, UserId = user!.Id });
            db.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = await UserRoleAsync(db, second.Id) });
            db.Domains.Add(new Domain { TenantId = first, Name = "first-company.example" });
            db.Domains.Add(new Domain { TenantId = second.Id, Name = "second-company.example" });
            await db.SaveChangesAsync();

            var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
            foreach ((long tenant, string address) in new[] { (first, FirstAddress), (second.Id, SecondAddress) })
            {
                Mailbox box = await mailboxes.CreateMailboxAsync("Nina Test", MailboxType.Personal, user.Id, tenant);
                Assert.Null(await mailboxes.AddAddressAsync(box, address, isPrimary: true));
            }
        }

        async Task<long> TenantAsync(string name) => await db.Tenants.Where(t => t.Name == name).Select(t => t.Id).SingleAsync();
        long userId = await db.Users.IgnoreQueryFilters().Where(u => u.Username == Login).Select(u => u.Id).SingleAsync();
        long secondId = await TenantAsync("Second company");
        async Task<long> MailboxAsync(long tenant) => await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenant && m.OwnerUserId == userId).Select(m => m.Id).SingleAsync();
        return new Place(first, secondId, await TenantAsync("Strange company"), userId, await MailboxAsync(first), await MailboxAsync(secondId));
    }

    private static Task<long> UserRoleAsync(MatMailDbContext db, long tenantId)
        => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == tenantId && r.Name == TenantService.UserRoleName).Select(r => r.Id).FirstAsync();

    private async Task<HttpClient> SignedInAsync()
    {
        HttpClient browser = site.Browser();
        HttpResponseMessage response = await SignIn.PostAsync(browser, "/Account/Login", "/Account/Login", new Dictionary<string, string>
        {
            ["Input.LoginName"] = Login,
            ["Input.Password"] = PlatformFactory.AdminPassword,
            ["Input.Remember"] = "true",
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return browser;
    }

    private static async Task SwitchAsync(HttpClient browser, long tenantId)
        => Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostAsync(browser, "/Account", "/Account/SwitchTenant", new Dictionary<string, string> { ["tenantId"] = tenantId.ToString() })).StatusCode);

    /// <summary>A request of the client: the token of the session, and the number of the company its page shows (null: an earlier version of the client).</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, string url, string? company, object? body = null)
    {
        string token = (await browser.GetFromJsonAsync<JsonElement>("/api/mail/csrf")).GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Accept", "application/json");
        request.Headers.Add("X-CSRF-TOKEN", token);
        if (company is not null)
        {
            request.Headers.Add(MailApi.CompanyHeader, company);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<int> FoldersAsync(string name)
    {
        using IServiceScope scope = site.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().MailFolders.IgnoreQueryFilters().CountAsync(f => f.Name == name);
    }

    [DbFact]
    public async Task A_request_for_another_company_is_409_and_nothing_is_read_or_written()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();
        var folder = new { mailboxId = place.FirstMailbox, path = "Made in the first" };

        // the page and the session agree
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Get, "/api/mail/bootstrap", place.First.ToString())).StatusCode);

        await SwitchAsync(browser, place.Second);
        foreach ((HttpMethod method, string url, object? body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, "/api/mail/bootstrap", null),
            (HttpMethod.Get, $"/api/mail/counts?mailboxId={place.SecondMailbox}", null),   // even what one may read here: the page does not mean it
            (HttpMethod.Post, "/api/mail/folders", folder),
            (HttpMethod.Post, "/api/mail/folders", new { mailboxId = place.SecondMailbox, path = "Made in the first" }),
            (HttpMethod.Post, "/api/mail/sync", new { }),
        })
        {
            HttpResponseMessage refused = await SendAsync(browser, method, url, place.First.ToString(), body);
            Assert.Equal((url, HttpStatusCode.Conflict), (url, refused.StatusCode));

            JsonElement answer = await refused.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(place.Second, answer.GetProperty("company").GetProperty("id").GetInt64());
            Assert.Equal("Second company", answer.GetProperty("company").GetProperty("name").GetString());
            Assert.Equal(place.First, answer.GetProperty("wanted").GetInt64());
            Assert.Contains("Second company", answer.GetProperty("error").GetString());
        }

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(browser, HttpMethod.Get, "/api/mail/bootstrap", "not a number")).StatusCode);
        Assert.Equal(0, await FoldersAsync("Made in the first"));

        // back in the company of the page, the same request works
        await SwitchAsync(browser, place.First);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Post, "/api/mail/folders", place.First.ToString(), folder)).StatusCode);
        Assert.Equal(1, await FoldersAsync("Made in the first"));
    }

    [DbFact]
    public async Task The_event_stream_of_another_company_is_refused()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();

        // an event stream can send no headers: its number stands in the address
        Assert.Equal(HttpStatusCode.Conflict, (await browser.GetAsync($"/api/mail/events?company={place.Second}", HttpCompletionOption.ResponseHeadersRead)).StatusCode);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using HttpResponseMessage stream = await browser.GetAsync($"/api/mail/events?company={place.First}", HttpCompletionOption.ResponseHeadersRead, stop.Token);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType!.MediaType);
    }

    [DbFact]
    public async Task Without_a_number_everything_works_as_before()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();
        await SwitchAsync(browser, place.Second);

        HttpResponseMessage response = await SendAsync(browser, HttpMethod.Get, "/api/mail/bootstrap", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(place.Second, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("company").GetProperty("id").GetInt64());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(browser, HttpMethod.Post, "/api/mail/folders", null, new { mailboxId = place.SecondMailbox, path = "Without a number" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Mail")).StatusCode);
    }

    /// <summary>The client sends a person to the sign-in page for a 401 and keeps what they are writing; any other answer is a refusal.</summary>
    [DbFact]
    public async Task When_the_session_has_ended_a_change_is_401_too()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();
        string token = (await browser.GetFromJsonAsync<JsonElement>("/api/mail/csrf")).GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostAsync(browser, "/Account", "/Account/Logout")).StatusCode);

        foreach (HttpMethod method in new[] { HttpMethod.Post, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, method == HttpMethod.Post ? "/api/mail/drafts" : "/api/mail/drafts/1");
            request.Headers.Add("X-CSRF-TOKEN", token);
            request.Headers.Add(MailApi.CompanyHeader, place.First.ToString());
            request.Content = JsonContent.Create(new { from = FirstAddress, subject = "Written meanwhile" });
            Assert.Equal((method, HttpStatusCode.Unauthorized), (method, (await browser.SendAsync(request)).StatusCode));
        }
    }

    /// <summary>
    /// Somebody else signs in in another tab. The page of the first one says so and keeps what is being written: a new token would let it go on, and send mail
    /// from an address both may use under the wrong name.
    /// </summary>
    [DbFact]
    public async Task The_page_of_somebody_who_signed_in_before_learns_that_it_is_somebody_else_now()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();
        JsonElement mine = await browser.GetFromJsonAsync<JsonElement>("/api/mail/csrf");
        Assert.Equal(place.UserId, mine.GetProperty("userId").GetInt64());
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostAsync(browser, "/Account", "/Account/Logout")).StatusCode);
        await SignIn.LocalAsync(browser, "/Account/Login");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/mail/drafts") { Content = JsonContent.Create(new { from = FirstAddress, subject = "Written before" }) };
        request.Headers.Add("X-CSRF-TOKEN", mine.GetProperty("token").GetString());
        request.Headers.Add(MailApi.CompanyHeader, place.First.ToString());
        HttpResponseMessage response = await browser.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("\"outdated\":true", await response.Content.ReadAsStringAsync());
        Assert.NotEqual(place.UserId, (await browser.GetFromJsonAsync<JsonElement>("/api/mail/csrf")).GetProperty("userId").GetInt64());
    }

    [DbFact]
    public async Task A_refused_request_of_a_platform_administrator_is_not_in_the_log_of_the_company_that_is_open()
    {
        Place place = await SeedAsync();
        HttpClient browser = site.Browser();
        await SignIn.LocalAsync(browser, "/Account/Login");
        await SwitchAsync(browser, place.Second);
        async Task<int> LinesAsync()
        {
            using IServiceScope scope = site.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().ActivityLogs.IgnoreQueryFilters()
                .CountAsync(l => l.TenantId == place.Second && l.Message.Contains("/api/mail/folders"));
        }

        // the page still shows their own company: nothing was done in this one
        var folder = new { mailboxId = place.FirstMailbox, path = "Made by the administrator" };
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(browser, HttpMethod.Post, "/api/mail/folders", place.First.ToString(), folder)).StatusCode);
        Assert.Equal(0, await LinesAsync());

        // what they really try there is noted, also when it does not work
        Assert.NotEqual(HttpStatusCode.Conflict, (await SendAsync(browser, HttpMethod.Post, "/api/mail/folders", place.Second.ToString(), folder)).StatusCode);
        Assert.Equal(1, await LinesAsync());
    }

    /// <summary>A page that shows another company does not mean this one, so what this one demands is no answer to it: the person would read an error they can do nothing about.</summary>
    [DbTheory]
    [InlineData(true)]    // the open company demands a second factor
    [InlineData(false)]   // there is no mail for them in it
    public async Task What_the_open_company_demands_is_no_answer_to_a_page_of_another(bool secondFactor)
    {
        Place place = await SeedAsync();
        await ChangeSecondAsync(locked: true);
        try
        {
            HttpClient browser = await SignedInAsync();
            string token = (await browser.GetFromJsonAsync<JsonElement>("/api/mail/csrf")).GetProperty("token").GetString()!;
            await SwitchAsync(browser, place.Second);
            async Task<HttpStatusCode> AskAsync(HttpMethod method, string url, long? company)
            {
                using var request = new HttpRequestMessage(method, url);
                request.Headers.Add("X-CSRF-TOKEN", token);
                request.Headers.Add(MailApi.CompanyHeader, company?.ToString() ?? string.Empty);
                return (await browser.SendAsync(request)).StatusCode;
            }

            Assert.Equal(HttpStatusCode.Conflict, await AskAsync(HttpMethod.Get, "/api/mail/bootstrap", place.First));
            Assert.Equal(HttpStatusCode.Conflict, await AskAsync(HttpMethod.Post, "/api/mail/drafts", place.First));

            // a page of this company, and one that names none, is refused as before
            Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(HttpMethod.Get, "/api/mail/bootstrap", place.Second));
            Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(HttpMethod.Get, "/api/mail/bootstrap", null));
        }
        finally
        {
            await ChangeSecondAsync(locked: false);
        }

        async Task ChangeSecondAsync(bool locked)
        {
            using IServiceScope scope = site.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            if (secondFactor)
            {
                await db.Tenants.Where(t => t.Id == place.Second).ExecuteUpdateAsync(s => s.SetProperty(t => t.TwoFactorMode, locked ? TwoFactorMode.Everyone : TwoFactorMode.Optional));
                return;
            }

            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            long role = await UserRoleAsync(db, place.Second);
            if (locked)
            {
                await db.UserRoles.Where(r => r.UserId == place.UserId && r.RoleId == role).ExecuteDeleteAsync();
                return;
            }

            db.UserRoles.Add(new UserRole { UserId = place.UserId, RoleId = role });
            await db.SaveChangesAsync();
        }
    }

    [DbFact]
    public async Task The_card_of_another_company_is_409()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();

        // the open one: the page as always
        HttpResponseMessage own = await browser.GetAsync($"/Mail?company={place.First}");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Contains("id=\"mail-app\"", await own.Content.ReadAsStringAsync());

        // another one of theirs: a question instead of the client, and nothing is switched by an address
        HttpResponseMessage other = await browser.GetAsync($"/Mail?company={place.Second}");
        string card = await other.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Contains("This belongs to Second company.", card);
        Assert.Contains($"name=\"tenantId\" value=\"{place.Second}\"", card);
        Assert.Contains($"data-company=\"{place.First}\"", card);
        Assert.DoesNotContain("id=\"mail-app\"", card);
        Assert.DoesNotContain("mail-core.js", card);

        // not theirs, or no company at all: their own mail, and why; the name of a strange company is not told
        foreach (long strange in new[] { place.Stranger, 999_999 })
        {
            HttpResponseMessage refused = await browser.GetAsync($"/Mail?company={strange}");
            Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
            Assert.StartsWith("/Mail", refused.Headers.Location!.OriginalString);
            string page = await browser.GetStringAsync("/Mail");
            Assert.Contains("You no longer belong to this company.", page);
            Assert.DoesNotContain("Strange company", page);
        }
    }

    [DbFact]
    public async Task The_bootstrap_names_the_company_and_the_address_of_every_mailbox()
    {
        Place place = await SeedAsync();
        HttpClient browser = await SignedInAsync();

        async Task CheckAsync(long tenant, string name, long mailbox, string address, bool home)
        {
            JsonElement boot = await browser.GetFromJsonAsync<JsonElement>("/api/mail/bootstrap");
            Assert.Equal(tenant, boot.GetProperty("company").GetProperty("id").GetInt64());
            Assert.Equal(name, boot.GetProperty("company").GetProperty("name").GetString());
            Assert.Equal(home, boot.GetProperty("company").GetProperty("home").GetBoolean());
            JsonElement box = Assert.Single(boot.GetProperty("mailboxes").EnumerateArray().ToList());
            Assert.Equal(mailbox, box.GetProperty("id").GetInt64());
            Assert.Equal(address, box.GetProperty("address").GetString());

            JsonElement user = boot.GetProperty("user");
            Assert.Equal(place.First, user.GetProperty("homeCompanyId").GetInt64());
            Assert.Equal(new[] { place.First, place.Second }.Order(), user.GetProperty("companyIds").EnumerateArray().Select(id => id.GetInt64()).Order());
            Assert.False(user.GetProperty("managesMailboxes").GetBoolean());
        }

        string first;
        using (IServiceScope scope = site.Services.CreateScope())
        {
            first = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Tenants.Where(t => t.Id == place.First).Select(t => t.Name).SingleAsync();
        }

        await CheckAsync(place.First, first, place.FirstMailbox, FirstAddress, home: true);
        await SwitchAsync(browser, place.Second);
        await CheckAsync(place.Second, "Second company", place.SecondMailbox, SecondAddress, home: false);
    }
}
