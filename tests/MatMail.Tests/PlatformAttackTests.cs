using System.Globalization;
using System.Net;
using System.Security.Claims;
using MatMail.Data;
using MatMail.Platform;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The platform against somebody who does not use it the way it is meant: everything a page can be asked without being offered it, ids of other
/// companies, two at once, words that do not fit. What is refused leaves nothing behind.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class PlatformAttackTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string EditPage = "/Platform/Tenants/Edit";
    private const string TheForm = "name=\"Input.Name\"";
    private readonly PageDriver _pages = new(site);

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static (HttpStatusCode Status, string? Location) AnswerOf(HttpResponseMessage answer) => (answer.StatusCode, answer.Headers.Location?.OriginalString);

    /// <summary>Every page below /Platform with every way to call it, as the application has them: a new one is in here by itself.</summary>
    private async Task<List<(string Method, string Url)>> CallsAsync()
    {
        IActionDescriptorCollectionProvider pages = site.Services.GetRequiredService<IActionDescriptorCollectionProvider>();
        PageLoader loader = site.Services.GetRequiredService<PageLoader>();
        var calls = new List<(string, string)>();
        foreach (PageActionDescriptor page in pages.ActionDescriptors.Items.OfType<PageActionDescriptor>().Where(p => p.ViewEnginePath.StartsWith("/Platform/", StringComparison.Ordinal)))
        {
            string url = "/" + page.AttributeRouteInfo!.Template;
            CompiledPageActionDescriptor compiled = await loader.LoadAsync(page, EndpointMetadataCollection.Empty);
            calls.AddRange(compiled.HandlerMethods.Select(h => (h.HttpMethod.ToUpperInvariant(), h.Name is null ? url : $"{url}?handler={h.Name}")));
        }

        return calls;
    }

    [DbFact]
    public async Task Every_page_and_every_button_of_the_platform_is_closed_to_whoever_administers_only_a_company()
    {
        List<(string Method, string Url)> calls = await CallsAsync();
        foreach (string known in new[] { $"{EditPage}?handler=Delete", "/Platform/Administrators?handler=Revoke", "/Platform/Connections?handler=Check", "/Platform/Domains?handler=Confirm" })
        {
            Assert.Contains(("POST", known), calls);
        }

        long home = await _pages.HomeAsync();
        User boss = await _pages.PersonAsync(home, "boss", [.. Permissions.All]);
        HttpClient administrator = await _pages.SignedInAsync(boss.Username!);
        string token = SignInToken(await administrator.GetStringAsync("/Admin/Domains/Edit"));
        HttpClient stranger = site.Browser();
        string strangersToken = SignInToken(await stranger.GetStringAsync("/Account/Login"));
        string before = await StateAsync();
        foreach ((string method, string url) in calls)
        {
            Assert.Equal((method, url, HttpStatusCode.Redirect, "/Account/AccessDenied"), Told(await CallAsync(administrator, token)));
            Assert.Equal((method, url, HttpStatusCode.Redirect, "/Account/Login"), Told(await CallAsync(stranger, strangersToken)));

            (string, string, HttpStatusCode, string?) Told(HttpResponseMessage answer)
                => (method, url, answer.StatusCode, answer.Headers.Location is { } where ? new Uri(new Uri("http://localhost"), where).AbsolutePath : null);

            async Task<HttpResponseMessage> CallAsync(HttpClient who, string proof)
            {
                if (method != "POST")
                {
                    return await who.GetAsync(url);
                }

                // with the ids of what is there: a hole would be used, not only found
                return await who.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = proof, ["Id"] = Id(home), ["personId"] = Id(boss.Id), ["TenantId"] = Id(home), ["Company"] = "nobody",
                    ["Input.Name"] = "Taken over", ["Input.IsActive"] = "false", ["leaveCompanies"] = "true",
                }));
            }
        }

        Assert.Equal(before, await StateAsync());
    }

    private static string SignInToken(string html) => Support.IdentityBrowser.Token(html);

    /// <summary>What the calls above would have changed.</summary>
    private Task<string> StateAsync() => _pages.ReadAsync(async db =>
    {
        var companies = await db.Tenants.OrderBy(t => t.Id).Select(t => $"{t.Id} {t.Name} {t.IsActive}").ToListAsync();
        var rights = await db.Users.IgnoreQueryFilters().Where(u => u.IsSystemAdmin).OrderBy(u => u.Id).Select(u => u.Id.ToString()).ToListAsync();
        var settings = await db.SystemSettings.OrderBy(s => s.Key).Select(s => s.Key + "=" + s.Value).ToListAsync();
        return string.Join('|', companies.Concat(rights).Concat(settings));
    });

    [DbFact]
    public async Task A_domain_of_another_company_is_out_of_reach_below_the_administration()
    {
        Tenant company = await _pages.CompanyAsync("Owner");
        string name = $"o{Guid.NewGuid().ToString("N")[..8]}.example";
        await _pages.WriteAsync(db => db.Domains.Add(new Domain { TenantId = company.Id, Name = name, Notes = "theirs", IsActive = true }));
        long id = await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
        User boss = await _pages.PersonAsync(await _pages.HomeAsync(), "boss", [.. Permissions.All]);

        // somebody who administers another company, and the platform administrator while another company is open
        foreach (HttpClient browser in new[] { await _pages.SignedInAsync(boss.Username!), await _pages.SignedInAsync() })
        {
            string page = $"/Admin/Domains/Edit?id={id}";
            Assert.Equal((HttpStatusCode.Redirect, "/Admin/Domains"), AnswerOf(await browser.GetAsync(page)));
            foreach (string target in new[] { page, page + "&handler=Delete" })
            {
                HttpResponseMessage answer = await PageDriver.SubmitAsync(browser, "/Admin/Domains/Edit", TheForm, target, ("Id", Id(id)), ("Input.Name", name), ("Input.IsActive", "false"), ("Input.Notes", "mine"));
                Assert.Equal((target, HttpStatusCode.Redirect, "/Admin/Domains"), (target, answer.StatusCode, answer.Headers.Location?.OriginalString));
                Assert.Contains("This entry no longer exists.", await PageDriver.TextAsync(browser, "/Admin/Domains"));
            }

            // nor does its name become theirs
            HttpResponseMessage again = await PageDriver.SubmitAsync(browser, "/Admin/Domains/Edit", TheForm, null, ("Input.Name", " " + name.ToUpperInvariant() + " "), ("Input.IsActive", "true"));
            Assert.Contains(DomainService.NameTaken, PageDriver.TextOf(await again.Content.ReadAsStringAsync()));
        }

        Domain domain = await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().SingleAsync(d => d.Id == id));
        Assert.Equal((company.Id, "theirs", true), (domain.TenantId, domain.Notes, domain.IsActive));
    }

    // ---- companies -------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_name_that_does_not_fit_is_said_at_its_field_and_nothing_is_left()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string longName = new('x', TenantService.NameLength + 1), fits = PageDriver.New("Fits");
        async Task<string> CreateAsync(string company, string person)
        {
            HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null,
                ("Input.Name", company), ("Input.Administrator", "other"), ("Input.AdminEmail", "long@example.net"), ("Input.AdminName", person), ("Input.AdminPassword", "Boss-Passw0rd!"));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            return await answer.Content.ReadAsStringAsync();
        }

        int before = await _pages.ReadAsync(db => db.Tenants.CountAsync());
        Assert.Equal("Input_Name", WrongField(await CreateAsync(longName, "The Boss")));
        Assert.Equal("Input_AdminName", WrongField(await CreateAsync(fits, longName)));
        Assert.Equal(before, await _pages.ReadAsync(db => db.Tenants.CountAsync()));
        Assert.False(await _pages.ReadAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "long@example.net")));

        // the same for the name of one that is there; the longest one that fits is saved, and markup is a name like any other
        Tenant company = await _pages.CompanyAsync("Short");
        string page = $"{EditPage}?id={company.Id}";
        HttpResponseMessage renamed = await PageDriver.SubmitAsync(admin, page, TheForm, null, ("Input.Name", longName), ("Input.IsActive", "true"));
        Assert.Equal("Input_Name", WrongField(await renamed.Content.ReadAsStringAsync()));
        string markup = ("<script>alert(1)</script>" + new string('y', 200))[..TenantService.NameLength];
        Assert.Equal((HttpStatusCode.Redirect, "/Platform/Tenants"), AnswerOf(await PageDriver.SubmitAsync(admin, page, TheForm, null, ("Input.Name", markup), ("Input.IsActive", "true"))));
        foreach (string shown in new[] { page, "/Platform", "/Platform/Tenants", "/Platform/New?What=domain" })
        {
            string html = await admin.GetStringAsync(shown);
            Assert.Contains("alert(1)", html);
            Assert.DoesNotContain("<script>alert(1)", html);
        }
    }

    /// <summary>The field "The name is too long." leads to.</summary>
    private static string WrongField(string html)
        => System.Text.RegularExpressions.Regex.Match(html, "<a[^>]*href=\"#([^\"]+)\"[^>]*>\\s*" + System.Text.RegularExpressions.Regex.Escape(TenantService.NameTooLong)).Groups[1].Value;

    [DbFact]
    public async Task Two_clicks_make_one_company_and_the_second_answer_says_so()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string name = PageDriver.New("Twice");
        Task<HttpResponseMessage> ClickAsync() => PageDriver.SubmitAsync(admin, EditPage, TheForm, null,
            ("Input.Name", name), ("Input.Administrator", "other"), ("Input.AdminEmail", $"{name.Replace(' ', '-')}@example.net"), ("Input.AdminName", "Boss"), ("Input.AdminPassword", "Boss-Passw0rd!"));
        HttpResponseMessage[] answers = await Task.WhenAll(ClickAsync(), ClickAsync());
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Redirect], answers.Select(a => a.StatusCode).Order());
        Assert.Contains(TenantService.NameTaken, PageDriver.TextOf(await answers.Single(a => a.StatusCode == HttpStatusCode.OK).Content.ReadAsStringAsync()));
        Assert.Equal((1, 1), await _pages.ReadAsync(async db => (await db.Tenants.CountAsync(t => t.Name == name), await db.Users.IgnoreQueryFilters().CountAsync(u => u.Email == name.ToLower().Replace(' ', '-') + "@example.net"))));
    }

    [DbFact]
    public async Task Deleting_asks_with_a_few_names_and_leaves_a_line_in_the_events()
    {
        Tenant company = await _pages.CompanyAsync("Busy"), other = await _pages.CompanyAsync("Hosts guests");
        for (int i = 0; i < 7; i++)
        {
            User person = await _pages.PersonAsync(company.Id, $"p{i}");
            await _pages.WriteAsync(db => db.TenantMemberships.Add(new TenantMembership { TenantId = other.Id, UserId = person.Id }));
        }

        HttpClient admin = await _pages.SignedInAsync();
        string page = $"{EditPage}?id={company.Id}";
        string html = WebUtility.HtmlDecode(await admin.GetStringAsync(page));
        Assert.Matches("Also working in other companies: p0-[^:.]* \\+2\\. Access there ends too\\.", html);

        // open in another window meanwhile: whatever is pressed there says that it is gone
        HttpClient second = await _pages.SignedInAsync();
        string theirs = await second.GetStringAsync(page);
        Assert.Equal((HttpStatusCode.Redirect, "/Platform/Tenants"), AnswerOf(await PageDriver.SubmitAsync(admin, page, TheForm, page + "&handler=Delete")));
        Assert.True(await _pages.ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().AnyAsync(l => l.TenantId == null && l.Message == $"The tenant '{company.Name}' was deleted." && l.UserId != null)));
        foreach (string target in new[] { page, page + "&handler=Delete", page + "&handler=AddMe" })
        {
            HttpResponseMessage late = await second.PostAsync(target, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = SignInToken(theirs), ["Id"] = Id(company.Id), ["Input.Name"] = company.Name, ["Input.IsActive"] = "true",
            }));
            Assert.Equal((target, HttpStatusCode.Redirect, "/Platform/Tenants"), (target, late.StatusCode, late.Headers.Location?.OriginalString));
        }

        Assert.False(await _pages.ReadAsync(db => db.Tenants.AnyAsync(t => t.Name == company.Name)));
        Assert.False(await _pages.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == other.Id)));
    }

    [DbFact]
    public async Task All_companies_are_not_in_the_colours_of_the_one_that_is_open()
    {
        const string green = "0f766e";
        Tenant company = await _pages.CompanyAsync("Green");
        await _pages.WriteAsync(db => db.TenantBrandings.Add(new TenantBranding { TenantId = company.Id, AccentColor = "#" + green }));
        HttpClient admin = await _pages.SignedInAsync();
        await PageDriver.SubmitAsync(admin, "/Platform", "action=\"/Account/SwitchTenant\"", "/Account/SwitchTenant", ("tenantId", Id(company.Id)), ("returnUrl", "/Admin"));
        Assert.Contains(green, await admin.GetStringAsync("/Admin"));
        Assert.DoesNotContain(green, await admin.GetStringAsync("/Platform"));
    }

    [DbFact]
    public async Task Nobody_is_offered_to_join_a_company_that_is_switched_off()
    {
        Tenant company = await _pages.CompanyAsync("Switched off");
        HttpClient admin = await _pages.SignedInAsync();
        string page = $"{EditPage}?id={company.Id}";
        Assert.Contains("handler=AddMe", await admin.GetStringAsync(page));
        await _pages.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == company.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.DoesNotContain("handler=AddMe", await admin.GetStringAsync(page));
        await PageDriver.SubmitAsync(admin, page, TheForm, page + "&handler=AddMe");
        Assert.False(await _pages.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == company.Id)));
    }

    // ---- the account for the messages of MatMail ---------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_chosen_account_is_shown_as_long_as_it_is_used()
    {
        Tenant company = await _pages.CompanyAsync("Changes its mind");
        string address = $"chosen-{Guid.NewGuid().ToString("N")[..8]}@example.net";
        await _pages.WriteAsync(db => db.MailAccounts.Add(new MailAccount { TenantId = company.Id, Name = "Chosen", Address = address, SendHost = "smtp.example.net" }));
        long id = await _pages.ReadAsync(db => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Address == address).Select(a => a.Id).SingleAsync());
        await _pages.WorkAsync(async (services, _) =>
        {
            await services.GetRequiredService<SystemMailSetting>().SaveAsync(id);
            return 0;
        });

        // its company makes it an account for backups: MatMail goes on using it, so the page must not say "Automatic"
        const string nothing = "Nothing goes out through this account. Choose another one.", choose = "Choose one only platform administrators can read.";
        await _pages.WorkAsync((_, db) => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Role, MailAccountRole.Backup)));
        HttpClient admin = await _pages.SignedInAsync();
        string text = await PageDriver.TextAsync(admin, "/Platform/Settings");
        Assert.Contains($"{address} – {company.Name}", text);
        Assert.Contains(choose, text);
        Assert.DoesNotContain(nothing, text);
        Assert.Equal(id, await _pages.WorkAsync((services, _) => services.GetRequiredService<SystemMailSetting>().ChosenAsync()));

        // it switches it off: nothing else takes its place, and nothing goes out. The page says both.
        await _pages.WorkAsync((_, db) => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, false)));
        text = await PageDriver.TextAsync(admin, "/Platform/Settings");
        Assert.Contains($"{address} – {company.Name} (switched off)", text);
        Assert.Contains(nothing, text);
        Assert.Equal(id, await _pages.WorkAsync((services, _) => services.GetRequiredService<SystemMailSetting>().ChosenAsync()));
        await _pages.WorkAsync((_, db) => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Id == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsEnabled, true).SetProperty(a => a.SendHost, (string?)null)));
        text = await PageDriver.TextAsync(admin, "/Platform/Settings");
        Assert.Contains($"{address} – {company.Name} (no outgoing server)", text);
        Assert.Contains(nothing, text);

        // it goes, and the choice with it
        await _pages.WorkAsync((_, db) => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Id == id).ExecuteDeleteAsync());
        Assert.Null(await _pages.WorkAsync((services, _) => services.GetRequiredService<SystemMailSetting>().ChosenAsync()));
        text = await PageDriver.TextAsync(admin, "/Platform/Settings");
        Assert.DoesNotContain(address, text);
        Assert.Contains("With several companies MatMail chooses no account by itself. Links to confirm an address go out directly then.", text);
        Assert.DoesNotContain(choose, text);
    }

    // ---- the dashboard and the branding of a company -----------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_number_of_the_dashboard_is_the_number_of_rows_behind_its_button()
    {
        Tenant company = await _pages.CompanyAsync("Counts");
        User boss = await _pages.PersonAsync(company.Id, "boss", [.. Permissions.All]);
        User guest = await _pages.PersonAsync(await _pages.HomeAsync(), "guest"), off = await _pages.PersonAsync(company.Id, "off"), waits = await _pages.PersonAsync(company.Id, "waits");
        long before = await UnassignedAsync();
        await _pages.WorkAsync(async (services, db) =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = company.Id, UserId = guest.Id });
            await db.SaveChangesAsync();
            foreach (User person in new[] { guest, off, waits })
            {
                await db.Users.IgnoreQueryFilters().Where(u => u.Id == person.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, (string?)null).SetProperty(u => u.IsActive, person.Id != off.Id));
            }

            // one message waits, one was thrown away
            Mailbox unassigned = await services.GetRequiredService<MailboxService>().GetUnassignedMailboxAsync(company.Id);
            foreach (FolderKind kind in new[] { FolderKind.Inbox, FolderKind.Trash })
            {
                MailFolder folder = await db.MailFolders.IgnoreQueryFilters().SingleAsync(f => f.MailboxId == unassigned.Id && f.Kind == kind);
                db.MailMessages.Add(new MailMessage { TenantId = company.Id, MailboxId = unassigned.Id, FolderId = folder.Id, Subject = "Lost in " + kind, ReceivedDate = DateTime.UtcNow });
            }

            return await db.SaveChangesAsync();
        });

        HttpClient browser = await _pages.SignedInAsync(boss.Username!);
        string dashboard = await PageDriver.TextAsync(browser, "/Admin");
        Assert.Contains("People without an e-mail address: 1 ", dashboard);
        (IReadOnlyList<PersonRow> rows, int count) = await _pages.WorkAsync((services, _) =>
        {
            services.GetRequiredService<CurrentUser>().RunAs(boss.Id, company.Id, false, Permissions.All);
            return services.GetRequiredService<PeopleService>().ListAsync(new PeopleQuery(Show: "noemail"));
        });
        Assert.Equal((1, waits.DisplayName), (count, Assert.Single(rows).Name));   // neither the guest nor whoever cannot sign in anyway

        Assert.Contains("Unassigned messages: 1 ", dashboard);
        string waiting = await PageDriver.TextAsync(browser, "/Admin/Unassigned");
        Assert.Contains("Lost in Inbox", waiting);
        Assert.DoesNotContain("Lost in Trash", waiting);
        Assert.Equal(before + 1, await UnassignedAsync());

        // what the platform outside is told of the whole server
        Task<long> UnassignedAsync() => _pages.WorkAsync(async (services, _) => (await services.GetRequiredService<InstanceOverviewService>().GetSnapshotAsync()).Unassigned);
    }

    [DbTheory]
    [InlineData("/Platform", "Company", "People", "External accounts")]
    [InlineData("/Platform/Tenants", "Company", "Administrators")]
    [InlineData("/Platform/Users", "Person", "Companies", "Sign-in")]
    [InlineData("/Platform/Administrators", "Person", "Company")]
    [InlineData("/Platform/Mailboxes", "Mailbox", "Company")]   // the address stands below the name: the next test
    [InlineData("/Platform/Queue?Status=Sent", "Message", "Company", "Recipients", "Status")]
    public async Task A_phone_shows_who_belongs_where_and_how_they_sign_in(string page, params string[] columns)
    {
        long home = await _pages.HomeAsync();   // a table without rows has no columns
        await _pages.WriteAsync(db =>
        {
            db.Mailboxes.Add(new Mailbox { TenantId = home, Name = PageDriver.New("Box"), Type = MailboxType.Shared });
            db.OutboundMessages.Add(new OutboundMessage { TenantId = home, EnvelopeFrom = "a@example.org", Recipients = ["b@example.net"], Status = OutboundStatus.Sent, NextAttemptDate = DateTime.UtcNow });
        });
        string html = await (await _pages.SignedInAsync()).GetStringAsync(page);
        Assert.Equal(columns, System.Text.RegularExpressions.Regex.Matches(html, "<th(?: class=\"(?<class>[^\"]*)\")?>(?<text>[^<]+)</th>")
            .Where(th => !th.Groups["class"].Value.Contains("mat-hide-sm")).Select(th => WebUtility.HtmlDecode(th.Groups["text"].Value)));
    }

    [DbFact]
    public async Task A_phone_shows_the_address_of_a_mailbox_below_its_name()
    {
        long home = await _pages.HomeAsync();
        string name = PageDriver.New("Box"), address = name.ToLowerInvariant().Replace(' ', '-') + "@example.org";
        await _pages.WriteAsync(db =>
        {
            var box = new Mailbox { TenantId = home, Name = name, Type = MailboxType.Shared };
            box.Aliases.Add(new MailboxAlias { TenantId = home, Address = address, IsPrimary = true });
            db.Mailboxes.Add(box);
        });
        string html = await (await _pages.SignedInAsync()).GetStringAsync("/Platform/Mailboxes?Search=" + Uri.EscapeDataString(name));
        Assert.Matches("<td class=\"mat-table__primary\"[^>]*>(?:(?!</td>)[\\s\\S])*<small>" + System.Text.RegularExpressions.Regex.Escape(address) + "</small>", html);
    }

    [DbFact]
    public async Task A_search_without_a_result_does_not_call_the_queue_empty()
        => Assert.Contains("No messages match your search.", await PageDriver.TextAsync(await _pages.SignedInAsync(), "/Platform/Queue?Search=nobody-writes-this"));

    [DbFact]
    public async Task The_queue_opens_with_what_has_not_left_yet_as_in_a_company()
    {
        long home = await _pages.HomeAsync();
        string word = PageDriver.New("Offer").Replace(' ', '-');
        await _pages.WriteAsync(db =>
        {
            foreach (OutboundStatus status in new[] { OutboundStatus.Failed, OutboundStatus.Sent, OutboundStatus.Cancelled })
            {
                db.OutboundMessages.Add(new OutboundMessage { TenantId = home, Subject = word + status, EnvelopeFrom = "a@example.org", Recipients = ["b@example.net"], Status = status, NextAttemptDate = DateTime.UtcNow });
            }
        });
        HttpClient browser = await _pages.SignedInAsync();
        foreach (string page in new[] { "/Platform/Queue", "/Admin/Queue" })
        {
            Assert.Equal([word + "Failed"], await SubjectsAsync(page));
            Assert.Equal([word + "Cancelled", word + "Failed", word + "Sent"], await SubjectsAsync(page + "?Status=All"));
        }

        async Task<IEnumerable<string>> SubjectsAsync(string page)
            => System.Text.RegularExpressions.Regex.Matches(await PageDriver.TextAsync(browser, page), word + "[A-Z][a-z]+").Select(m => m.Value).Distinct().Order();
    }

    [DbFact]
    public async Task What_does_not_fit_into_the_branding_is_said_at_its_field()
    {
        Tenant company = await _pages.CompanyAsync("Brand"), other = await _pages.CompanyAsync("Has the address");
        string slug = "s" + Guid.NewGuid().ToString("N")[..8];
        await _pages.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == other.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Slug, slug)));
        User boss = await _pages.PersonAsync(company.Id, "boss", [.. Permissions.All]);
        HttpClient browser = await _pages.SignedInAsync(boss.Username!);
        foreach ((string field, string value, string expected) in new[]
                 {
                     ("BrandName", new string('x', BrandingService.NameLength + 1), BrandingService.NameTooLong), ("Slug", slug.ToUpperInvariant(), BrandingService.SlugTaken),
                     ("Slug", "no spaces please", BrandingService.SlugInvalid), ("Website", "https://example.com/" + new string('x', BrandingService.WebsiteLength), BrandingService.WebsiteTooLong),
                 })
        {
            HttpResponseMessage answer = await PostBrandingAsync(browser, field, value);
            string html = await answer.Content.ReadAsStringAsync();
            Assert.Equal((field, HttpStatusCode.OK), (field, answer.StatusCode));
            Assert.Matches($"<a[^>]*href=\"#Input_{field}\"[^>]*>\\s*{System.Text.RegularExpressions.Regex.Escape(WebUtility.HtmlEncode(expected))}", html);
        }

        Assert.False(await _pages.ReadAsync(db => db.TenantBrandings.IgnoreQueryFilters().AnyAsync(b => b.TenantId == company.Id)));
    }

    private static async Task<HttpResponseMessage> PostBrandingAsync(HttpClient browser, string field, string value)
    {
        using var form = new MultipartFormDataContent();
        foreach ((string name, string hidden) in (await SignIn.HiddenFieldsAsync(browser, "/Admin/Branding")).Append(new("Input." + field, value)))
        {
            form.Add(new StringContent(hidden), name);
        }

        return await browser.PostAsync("/Admin/Branding", form);
    }
}

/// <summary>The same for the page of the connections while MatIdentity is connected.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class ConnectionsAttackTests(IdentityPlatformFactory site) : IClassFixture<IdentityPlatformFactory>
{
    private const string Page = "/Platform/Connections";
    private const string TheForm = "name=\"Company\"";
    private readonly PageDriver _pages = new(site);

    [DbFact]
    public async Task A_company_that_is_gone_or_off_is_no_choice_and_an_unconfirmed_domain_says_so()
    {
        Tenant off = await _pages.CompanyAsync("Off"), gone = await _pages.CompanyAsync("Gone"), stays = await _pages.CompanyAsync("Stays");
        string waits = $"w{Guid.NewGuid().ToString("N")[..8]}.example", confirmed = $"c{Guid.NewGuid().ToString("N")[..8]}.example";
        await _pages.WriteAsync(db => db.Domains.AddRange(
            new Domain { TenantId = stays.Id, Name = waits }, new Domain { TenantId = stays.Id, Name = confirmed, VerifiedDate = DateTime.UtcNow }));
        await _pages.WorkAsync(async (services, db) =>
        {
            await db.Tenants.Where(t => t.Id == off.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
            Assert.Null(await services.GetRequiredService<TenantService>().DeleteAsync(gone.Id));
            return 0;
        });

        HttpClient admin = await _pages.SignedInAsync();
        foreach (string company in new[] { off.Id.ToString(CultureInfo.InvariantCulture), gone.Id.ToString(CultureInfo.InvariantCulture), "-1", "99999999999999999999", "everybody" })
        {
            HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, Page, TheForm, null, ("Company", company));
            Assert.Equal((company, HttpStatusCode.OK), (company, answer.StatusCode));
            Assert.Contains("Choose a company.", PageDriver.TextOf(await answer.Content.ReadAsStringAsync()));
        }

        Assert.False(await _pages.ReadAsync(db => db.SystemSettings.AnyAsync(s => s.Key == SystemSettings.NewPeopleTenant)));

        string text = await PageDriver.TextAsync(admin, Page);
        Assert.Contains($"{waits} – {stays.Name} (Not confirmed)", text);
        Assert.Contains($"{confirmed} – {stays.Name}", text);
        Assert.DoesNotContain($"{confirmed} – {stays.Name} (", text);
        Assert.DoesNotContain("test-secret", await admin.GetStringAsync(Page));
    }
}

/// <summary>The services behind the pages of the platform: two at once, ids that were posted directly, and a MatIdentity that is none.</summary>
public sealed class PlatformServiceAttackTests : IAsyncLifetime
{
    private readonly MatAccess _access = new(new MatPlatformOptions(MailPlatform.Describe));
    private readonly StandInServer _identity = new();
    private TestHost _host = null!;
    private Seed _seed = null!;
    private User _root = null!;

    private sealed class StandInServer : HttpMessageHandler
    {
        public string Text { get; set; } = string.Empty;

        public List<Uri?> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Text) });
        }
    }

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: services =>
        {
            services.AddSingleton(_access);
            services.AddSingleton(new MatPlatformSettings { AppId = "matmail", Authority = "http://identity.test" });
            services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, o =>
            {
                o.Backchannel = new HttpClient(_identity);
                o.MetadataAddress = "http://identity.test/.well-known/openid-configuration";
            });
        });
        _seed = await _host.SeedAsync();
        _root = await _host.CreateUserAsync(_seed.Tenant.Id, "root", isSystemAdmin: true);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<T> AsRootAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using IServiceScope scope = _host.ScopeAs(_root, [.. Permissions.All]);
        return await work(scope.ServiceProvider);
    }

    private Task<string?> RevokeAsync(User user, bool leaveCompanies = false)
        => AsRootAsync(services => services.GetRequiredService<PlatformAdminService>().RevokeAsync(user.Id, leaveCompanies));

    private Task<int> AdministratorsAsync() => _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.IsSystemAdmin));

    [DbFact]
    public async Task Two_who_take_the_right_from_each_other_leave_one()
    {
        User second = await _host.CreateUserAsync(_seed.Tenant.Id, "second", isSystemAdmin: true);
        await using DatabaseTrouble.HeldUser held = await _host.HoldAsync(_root);
        Task<string?> first = RevokeAsync(_root), other = RevokeAsync(second);
        await held.WaitForAsync(first, other);
        await held.ReleaseAsync();
        Assert.Single(await Task.WhenAll(first, other), error => error is null);
        Assert.Equal(1, await AdministratorsAsync());
    }

    [DbFact]
    public async Task Somebody_the_directory_locked_out_is_not_the_one_who_stays()
    {
        User locked = await _host.CreateUserAsync(_seed.Tenant.Id, "locked-out", isSystemAdmin: true);
        await _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == locked.Id)).DirectoryDisabledDate = DateTime.UtcNow);
        Assert.NotNull(await RevokeAsync(_root));
        Assert.Equal(2, await AdministratorsAsync());
        Assert.Null(await RevokeAsync(locked));
    }

    [DbFact]
    public async Task Whoever_is_no_platform_administrator_loses_nothing_by_a_posted_id()
    {
        long company = await AsRootAsync(async services => (await services.GetRequiredService<TenantService>().CreateAsync("Alice's second one", null)).Tenant!.Id);
        await _host.WriteAsync(async db =>
        {
            long role = await db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company && r.Name == TenantService.AdministratorRoleName).Select(r => r.Id).SingleAsync();
            db.TenantMemberships.Add(new TenantMembership { TenantId = company, UserId = _seed.Alice.Id });
            db.UserRoles.Add(new UserRole { UserId = _seed.Alice.Id, RoleId = role });
        });

        await RevokeAsync(_seed.Alice, leaveCompanies: true);
        Assert.True(await _host.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == company && m.UserId == _seed.Alice.Id)));
        Assert.Equal(UserService.NoSuchPerson, await AsRootAsync(services => services.GetRequiredService<PlatformAdminService>().RevokeAsync(987654, true)));
    }

    [DbFact]
    public async Task What_MatIdentity_decides_is_not_changed_here()
    {
        User decided = await _host.CreateUserAsync(_seed.Tenant.Id, "decided", isSystemAdmin: true);
        await _host.WriteAsync(async db =>
        {
            (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == decided.Id)).ExternalSubject = "sub-decided";
            (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id)).ExternalSubject = "sub-alice";
        });
        await _access.RememberAsync(new MatIdentityPerson("sub-decided", null, null, null, "admin", null, new ClaimsPrincipal()));
        await _access.RememberAsync(new MatIdentityPerson("sub-alice", null, null, null, "user", null, new ClaimsPrincipal()));

        // the next sign-in would undo both, so neither pretends to work
        Assert.Equal(PlatformAdminService.Decided, await RevokeAsync(decided));
        await AsRootAsync(async services =>
        {
            var admins = services.GetRequiredService<PlatformAdminService>();
            Assert.Equal((null, PlatformAdminService.Decided), await admins.FindAsync("alice"));
            Assert.Equal(PlatformAdminService.Decided, await admins.GrantAsync(_seed.Alice.Id));
            Assert.Null(await admins.GrantAsync(_seed.Bob.Id));   // MatIdentity says nothing about him
            return 0;
        });
        Assert.Equal(3, await AdministratorsAsync());
    }

    [DbFact]
    public async Task Two_companies_never_get_the_same_name_at_the_same_time()
    {
        long[] ids = await AsRootAsync(async services =>
        {
            var tenants = services.GetRequiredService<TenantService>();
            return new[] { (await tenants.CreateAsync("One", null)).Tenant!.Id, (await tenants.CreateAsync("Two", null)).Tenant!.Id };
        });

        // the first change waits for its row, the second one comes meanwhile with other capitals: the index of the database lets both through
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        await using var held = new DatabaseTrouble.HeldUser(_host, scope, await db.Database.BeginTransactionAsync(), _root.Id);
        await db.Database.ExecuteSqlAsync($"""UPDATE "Tenant" SET "UpdateDate" = now() WHERE "Id" = {ids[0]}""");
        Task<string?> RenameAsync(long id, string name) => AsRootAsync(services => services.GetRequiredService<TenantService>().UpdateAsync(id, name, null, isActive: true));
        Task<string?> first = RenameAsync(ids[0], "Twin");
        await held.WaitForAsync(first);
        Task<string?> second = RenameAsync(ids[1], "TWIN");
        await held.WaitForAsync(first, second);
        await held.ReleaseAsync();
        Assert.Equal((null, TenantService.NameTaken), (await first, await second));
    }

    [DbFact]
    public async Task Only_a_MatIdentity_counts_as_an_answer_of_MatIdentity()
    {
        Task<bool> AnswersAsync() => AsRootAsync(services => services.GetRequiredService<NewPeopleService>().AnswersAsync());

        foreach (string page in new[] { string.Empty, "<!doctype html><title>Welcome</title>", "[]", "\"authorization_endpoint\"", "{\"status\":\"ok\"}" })
        {
            _identity.Text = page;
            Assert.False(await AnswersAsync(), page);
        }

        _identity.Text = """{"issuer":"http://identity.test","authorization_endpoint":"http://identity.test/connect/authorize"}""";
        Assert.True(await AnswersAsync());
        Assert.Equal(["http://identity.test/.well-known/openid-configuration"], _identity.Asked.Select(a => a!.AbsoluteUri).Distinct());
    }
}
