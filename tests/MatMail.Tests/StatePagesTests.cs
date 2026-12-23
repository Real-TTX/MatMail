using System.Net;
using MatMail.Backup;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The pages that say how something went: the log, the accounts, the queue and the backups. What is stored in English stands there in the language of the
/// person, what is gone leads back to its list, and what did not work stays on the page that can repair it.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class StatePagesTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    [DbTheory]
    [InlineData("de-DE", "imap.example.org ist nicht erreichbar.")]
    [InlineData("en-US", "imap.example.org cannot be reached.")]
    public async Task What_is_stored_in_English_is_shown_in_the_language_of_the_person(string culture, string expected)
    {
        const string Stored = "imap.example.org: cannot connect (No such host is known.).";
        long account = await WorkAsync(async db =>
        {
            long home = await HomeAsync(db);
            var strato = new MailAccount
            {
                TenantId = home, Name = "Strato", Address = "info@example.org", ReceiveHost = "imap.example.org", ReceiveUsername = "info",
                LastSyncState = SyncState.Error, LastSyncDate = DateTime.UtcNow, LastSyncMessage = Stored,
            };
            db.MailAccounts.Add(strato);
            db.ActivityLogs.Add(new ActivityLog { TenantId = home, Category = ActivityCategory.Sync, Level = ActivityLevel.Error, Message = Stored });
            db.OutboundMessages.Add(Message(home, "Angebot", OutboundStatus.Failed, Stored));
            db.BackupRuns.Add(new BackupRun { PlanName = "Nightly", TargetName = "NAS", Status = BackupRunStatus.Failed, StartedDate = DateTime.UtcNow, FinishedDate = DateTime.UtcNow, Message = Stored });
            await db.SaveChangesAsync();
            return strato.Id;
        });
        HttpClient admin = await AdministratorAsync(culture);

        foreach (string page in new[] { "/Admin/Accounts", $"/Admin/Accounts/Edit?id={account}", "/Admin/Logs", "/Platform/Logs", "/Admin/Queue", "/Platform/Backup" })
        {
            string html = await TextAsync(admin, page);
            Assert.True(html.Contains(expected), $"{page} does not say: {expected}");
            Assert.False(html.Contains("cannot connect"), $"{page} shows what is stored");
        }

        // the technical reason is one click away, where somebody looks for it
        Assert.Contains("No such host is known.", await TextAsync(admin, "/Admin/Logs"));
    }

    [DbFact]
    public async Task The_queue_shows_what_has_not_left_yet_and_the_rest_on_request()
    {
        await WorkAsync(async db =>
        {
            long home = await HomeAsync(db);
            db.OutboundMessages.AddRange(
                Message(home, "Still-waiting", OutboundStatus.Pending), Message(home, "Tried-before", OutboundStatus.Pending, attempts: 2),
                Message(home, "Long-gone", OutboundStatus.Sent), Message(home, "Called-off", OutboundStatus.Cancelled));
            return await db.SaveChangesAsync();
        });
        HttpClient admin = await AdministratorAsync();

        string open = await TextAsync(admin, "/Admin/Queue");
        Assert.Contains("Still-waiting", open);
        Assert.Contains("Is tried again", open);
        Assert.DoesNotContain("Long-gone", open);
        Assert.DoesNotContain("Called-off", open);
        Assert.DoesNotContain("Clear finished", open);   // nothing of it stands in the list

        string all = await TextAsync(admin, "/Admin/Queue?Status=All");
        Assert.Contains("Still-waiting", all);
        Assert.Contains("Long-gone", all);
        Assert.Contains("Called-off", all);
        Assert.Contains("Clear finished", all);

        string sent = await TextAsync(admin, "/Admin/Queue?Status=Sent");
        Assert.Contains("Long-gone", sent);
        Assert.DoesNotContain("Still-waiting", sent);
    }

    [DbTheory]
    [InlineData("/Admin/Accounts/Edit?id=987654", "/Admin/Accounts")]
    [InlineData("/Admin/Relay/Edit?id=987654", "/Admin/Relay")]
    [InlineData("/Admin/Signatures/Edit?id=987654", "/Admin/Signatures")]
    [InlineData("/Admin/Templates/Edit?id=987654", "/Admin/Templates")]
    [InlineData("/Admin/Queue/Details?id=987654", "/Admin/Queue")]
    [InlineData("/Admin/Transfers/Details?id=987654", "/Admin/Transfers")]
    [InlineData("/Platform/Backup/Plan?id=987654", "/Platform/Backup/Plans")]
    [InlineData("/Platform/Backup/Target?id=987654", "/Platform/Backup/Targets")]
    public async Task What_is_gone_leads_to_its_list_which_says_so(string page, string list)
    {
        HttpClient admin = await AdministratorAsync();

        HttpResponseMessage gone = await admin.GetAsync(page);

        Assert.Equal(HttpStatusCode.Redirect, gone.StatusCode);
        Assert.Equal(list, gone.Headers.Location!.OriginalString);
        Assert.Contains("This entry no longer exists.", await TextAsync(admin, list));
        Assert.DoesNotContain("This entry no longer exists.", await TextAsync(admin, list));   // once
    }

    [DbFact]
    public async Task A_guest_can_have_a_signature_too_and_nobody_from_elsewhere()
    {
        (string guest, string stranger) = await WorkAsync(async db =>
        {
            long home = await HomeAsync(db);
            var other = new Tenant { Name = "Elsewhere " + Guid.NewGuid().ToString("N")[..6] };
            db.Tenants.Add(other);
            await db.SaveChangesAsync();
            string end = Guid.NewGuid().ToString("N")[..6];
            var visits = new User { TenantId = other.Id, Username = "guest-" + end, DisplayName = "Guest " + end };
            var stays = new User { TenantId = other.Id, Username = "stranger-" + end, DisplayName = "Stranger " + end };
            db.Users.AddRange(visits, stays);
            await db.SaveChangesAsync();
            db.TenantMemberships.Add(new TenantMembership { TenantId = home, UserId = visits.Id });
            await db.SaveChangesAsync();
            return (visits.DisplayName, stays.DisplayName);
        });
        HttpClient admin = await AdministratorAsync();

        foreach (string page in new[] { "/Admin/Signatures/Edit", "/Admin/Templates/Edit" })
        {
            string html = await TextAsync(admin, page);
            Assert.Contains(guest, html);
            Assert.DoesNotContain(stranger, html);
        }
    }

    [DbFact]
    public async Task A_target_that_does_not_work_is_saved_and_its_page_says_why()
    {
        string file = Path.GetTempFileName();   // a folder below a file cannot be made
        HttpClient admin = await AdministratorAsync("de-DE");

        HttpResponseMessage saved = await SignIn.PostAsync(admin, "/Platform/Backup/Target", "/Platform/Backup/Target", new Dictionary<string, string>
        {
            ["Input.Name"] = "Broken disk", ["Input.Kind"] = nameof(BackupTargetKind.Local), ["Input.IsActive"] = "true", ["Input.LocalFolder"] = Path.Combine(file, "backups"),
        });

        File.Delete(file);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        BackupTarget target = await WorkAsync(db => db.BackupTargets.AsNoTracking().SingleAsync(t => t.Name == "Broken disk"));
        Assert.False(target.LastCheckOk);
        Assert.Equal($"/Platform/Backup/Target?id={target.Id}", saved.Headers.Location!.OriginalString);
        string page = await TextAsync(admin, saved.Headers.Location.OriginalString);
        Assert.Contains("Das Ziel wurde gespeichert, funktioniert aber noch nicht.", page);
        Assert.Contains("ist fehlgeschlagen", page);   // "Die Prüfung vom … ist fehlgeschlagen"
        Assert.Contains("MatMail kann nicht in ", page);
    }

    [DbFact]
    public async Task The_restore_page_opens_with_what_is_on_this_server()
    {
        string folder = Path.Combine(site.DataDir, "backups-here");
        Directory.CreateDirectory(folder);
        long local = await WorkAsync(async db =>
        {
            var here = new BackupTarget { Name = "Here", Kind = BackupTargetKind.Local, Path = folder };
            db.BackupTargets.AddRange(here, new BackupTarget { Name = "A share", Kind = BackupTargetKind.Smb, Host = "nas.example.org", Share = "backups", Path = "x" });
            await db.SaveChangesAsync();
            return here.Id;
        });
        HttpClient admin = await AdministratorAsync();

        string html = await TextAsync(admin, "/Platform/Backup/Restore");

        Assert.Matches($"<option[^>]*(selected[^>]*value=\"{local}\"|value=\"{local}\"[^>]*selected)", html);
        Assert.DoesNotContain("nas.example.org", html);   // it was not asked
    }

    [DbFact]
    public async Task A_failed_restore_says_why_in_the_language_of_the_person()
    {
        new RestoreReport { Succeeded = false, Message = "The passphrase is wrong.", FinishedUtc = DateTime.UtcNow }.Save(site.DataDir);
        try
        {
            string html = await TextAsync(await AdministratorAsync("de-DE"), "/Platform/Backup");
            Assert.Contains("Die Passphrase ist falsch.", html);
            Assert.DoesNotContain("The passphrase is wrong.", html);
        }
        finally
        {
            RestoreReport.Clear(site.DataDir);
        }
    }

    [DbFact]
    public async Task An_error_says_what_happened_and_what_helps()
    {
        HttpClient browser = await AdministratorAsync();

        HttpResponseMessage missing = await browser.GetAsync("/there-is-no-such-page");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Page not found", await missing.Content.ReadAsStringAsync());

        Assert.Contains("Something went wrong", await browser.GetStringAsync("/Error"));
        string old = await browser.GetStringAsync("/Error?code=400");
        Assert.Contains("That did not work", old);
        Assert.Contains("load the page again", old);
    }

    // ---- helpers ----

    private static OutboundMessage Message(long tenant, string subject, OutboundStatus status, string? error = null, int attempts = 0) => new()
    {
        TenantId = tenant, Subject = subject, EnvelopeFrom = "info@example.org", Recipients = ["a@example.net"], Status = status, LastError = error, AttemptCount = attempts,
        NextAttemptDate = DateTime.UtcNow,
    };

    private static Task<long> HomeAsync(MatMailDbContext db) => db.Users.Where(u => u.Username == PlatformFactory.AdminUser).Select(u => u.TenantId).SingleAsync();

    private async Task<T> WorkAsync<T>(Func<MatMailDbContext, Task<T>> work)
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return await work(scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    private async Task<HttpClient> AdministratorAsync(string culture = "en-US")
    {
        HttpClient browser = site.Browser();
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
        await SignIn.LocalAsync(browser, "/Account/Login");
        return browser;
    }

    private static async Task<string> TextAsync(HttpClient browser, string page)
    {
        HttpResponseMessage response = await browser.GetAsync(page);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page}: {(int)response.StatusCode} {response.Headers.Location}");
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }
}
