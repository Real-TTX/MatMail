using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatMail.Api;
using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using MatMail.Tests.Support;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>The API for the desktop and the phone (docs/APP-API.md): how an app is connected, what holds it back, when it ends, and the copy it keeps.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class AppsApiTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string Devices = "/Account/Devices";
    private const string Me = AppsApi.Root + "/me";
    private const string Bootstrap = AppsApi.MailRoot + "/bootstrap";
    private const string Sync = AppsApi.Root + "/sync";

    private sealed record Start(string DeviceCode, string UserCode, string VerificationUrl);

    // ---- connecting --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_app_is_allowed_in_the_browser_and_can_be_disconnected_there()
    {
        User ann = await site.PersonAsync(await site.CompanyAsync("Devices"), "ann", withMailbox: true);
        HttpClient browser = await site.SignedInAsync(ann);
        Start start = await StartAsync();

        string question = await browser.ReadAsync(new Uri(start.VerificationUrl).PathAndQuery);
        Assert.Contains(start.UserCode, question);
        Assert.Contains("MatMail Desktop", question);
        Assert.Contains("Laptop of Ann", question);

        string key = await ConnectAsync(browser, start);
        AppDevice row = await site.WorkAsync((_, db) => db.AppDevices.AsNoTracking().SingleAsync(d => d.UserId == ann.Id));
        Assert.Equal(MatDeviceSignIn.Hash(key), row.KeyHash);   // the key itself is nowhere
        Assert.Contains("Laptop of Ann", await browser.ReadAsync(Devices));

        JsonElement me = await JsonAsync(App(key), Me);
        Assert.Equal(ann.Id, me.GetProperty("user").GetProperty("id").GetInt64());
        Assert.Equal(ann.Email, me.GetProperty("user").GetProperty("email").GetString());
        Assert.True(me.GetProperty("canUseMail").GetBoolean());
        Assert.Equal(JsonValueKind.Null, me.GetProperty("blocked").ValueKind);
        Assert.Single((await JsonAsync(App(key), Bootstrap)).GetProperty("mailboxes").EnumerateArray());

        // the key is good for the apps' API and nothing else, and the session of a browser is not good for it
        Assert.Equal(HttpStatusCode.Unauthorized, (await App(key).GetAsync("/api/mail/bootstrap")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await App(key).GetAsync("/Account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(Me)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(Bootstrap)).StatusCode);

        HttpResponseMessage gone = await new PageForm(await browser.GetStringAsync(Devices), "value=\"disconnect\"").With("do", "disconnect").SendAsync(browser);
        Assert.Equal(Devices + "?result=disconnected", gone.Headers.Location!.OriginalString);
        HttpResponseMessage refused = await App(key).GetAsync(Me);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.False(string.IsNullOrEmpty((await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()));   // not the error page
        Assert.Equal(2, await site.WorkAsync((_, db) => db.ActivityLogs.IgnoreQueryFilters().CountAsync(l => l.UserId == ann.Id && l.Message.Contains("the app on 'Laptop of Ann'"))));
    }

    [DbFact]
    public async Task An_app_that_signs_out_is_gone()
    {
        User ann = await site.PersonAsync(await site.CompanyAsync("Logout"), "ann");
        string key = await KeyAsync(ann);
        Assert.Equal(HttpStatusCode.NoContent, (await App(key).PostAsync(MatDeviceSignIn.Root + "/logout", null)).StatusCode);
        Assert.False(await WorksAsync(key));
    }

    [DbFact]
    public async Task Apps_end_where_the_sessions_end()
    {
        Tenant company = await site.CompanyAsync("Ends");
        User ann = await site.PersonAsync(company, "ann"), bea = await site.PersonAsync(company, "bea");
        string other = await KeyAsync(bea);

        string key = await KeyAsync(ann);
        Start waiting = await StartAsync();
        await AllowAsync(await site.SignedInAsync(ann), waiting);
        Assert.Null(await site.WorkAsync((services, _) => services.GetRequiredService<UserService>().ChangePasswordAsync(ann.Id, "Another-Passw0rd!")));
        Assert.False(await WorksAsync(key));
        Assert.Equal(HttpStatusCode.Gone, (await PollAsync(waiting)).StatusCode);   // allowed before, not fetched yet

        // the second factor: what was allowed without it
        User cai = await site.PersonAsync(company, "cai");
        key = await KeyAsync(cai);
        await site.EnrolAsync(cai);
        Assert.False(await WorksAsync(key));

        // switched off: refused at once
        User dan = await site.PersonAsync(company, "dan");
        key = await KeyAsync(dan);
        await site.ChangeAsync(dan, u => u.IsActive = false);
        Assert.False(await WorksAsync(key));

        Assert.True(await WorksAsync(other));
    }

    [DbFact]
    public async Task Signed_out_everywhere_by_MatIdentity_ends_the_apps_and_signed_out_of_one_session_does_not()
    {
        User ann = await site.PersonAsync(await site.CompanyAsync("Identity"), "ann");
        string subject = Guid.NewGuid().ToString("N"), key = await KeyAsync(ann);
        await site.ChangeAsync(ann, u => u.ExternalSubject = subject);

        await site.WorkAsync((services, _) => services.GetRequiredService<IdentitySessionService>().EndSessionsAsync(subject, "one-session"));
        Assert.True(await WorksAsync(key));
        await site.WorkAsync((services, _) => services.GetRequiredService<IdentitySessionService>().EndSessionsAsync(subject, null));
        Assert.False(await WorksAsync(key));
    }

    // ---- what holds an app back ----------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_request_names_its_company_and_only_an_own_one_counts()
    {
        Tenant home = await site.CompanyAsync("Home"), second = await site.CompanyAsync("Second"), strange = await site.CompanyAsync("Strange");
        User ann = await site.PersonAsync(home, "ann", withMailbox: true);
        await site.JoinAsync(ann, second);
        string key = await KeyAsync(ann);

        JsonElement me = await JsonAsync(App(key), Me);
        Assert.Equal(home.Id, me.GetProperty("company").GetProperty("id").GetInt64());
        Assert.Equal([home.Id, second.Id], me.GetProperty("companies").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()));
        Assert.Equal(second.Id, (await JsonAsync(App(key, second.Id), Me)).GetProperty("company").GetProperty("id").GetInt64());
        Assert.Empty((await JsonAsync(App(key, second.Id), Bootstrap)).GetProperty("mailboxes").EnumerateArray());

        foreach (string path in new[] { Me, Bootstrap, Sync + "/state" })
        {
            HttpResponseMessage refused = await App(key, strange.Id).GetAsync(path);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            string answer = await refused.Content.ReadAsStringAsync();
            Assert.Contains("\"code\":\"company\"", answer);
            Assert.DoesNotContain(strange.Name, answer);
        }

        // a platform administrator goes into other companies in the browser, where it is written down; never with an app
        await site.ChangeAsync(ann, u => u.IsSystemAdmin = true);
        Assert.Equal(HttpStatusCode.Conflict, (await App(key, strange.Id).GetAsync(Bootstrap)).StatusCode);
    }

    [DbFact]
    public async Task What_holds_somebody_in_the_browser_holds_the_app()
    {
        Tenant company = await site.CompanyAsync("Held");
        User ann = await site.PersonAsync(company, "ann", withMailbox: true);
        string key = await KeyAsync(ann);

        await site.ChangeAsync(ann, u => u.MustChangePassword = true);
        await HeldAsync("password");
        await site.ChangeAsync(ann, u => u.MustChangePassword = false);
        await site.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == company.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.TwoFactorMode, TwoFactorMode.Everyone)));
        await HeldAsync("twoFactor");
        await site.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == company.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.TwoFactorMode, TwoFactorMode.Optional)));
        Assert.Equal(HttpStatusCode.OK, (await App(key).GetAsync(Bootstrap)).StatusCode);

        // no role, no mail
        await site.WorkAsync((_, db) => db.UserRoles.Where(r => r.UserId == ann.Id).ExecuteDeleteAsync());
        Assert.False((await JsonAsync(App(key), Me)).GetProperty("canUseMail").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await App(key).GetAsync(Bootstrap)).StatusCode);

        async Task HeldAsync(string code)
        {
            Assert.Equal(code, (await JsonAsync(App(key), Me)).GetProperty("blocked").GetString());
            foreach (string path in new[] { Bootstrap, Sync + "/state" })
            {
                HttpResponseMessage held = await App(key).GetAsync(path);
                Assert.Equal(HttpStatusCode.Forbidden, held.StatusCode);
                Assert.Equal(code, (await held.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }
        }
    }

    // ---- mail ----------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_app_reads_changes_and_sends_like_the_web_client()
    {
        User ann = await site.PersonAsync(await site.CompanyAsync("Mail"), "ann", withMailbox: true), bea = await site.PersonAsync(await site.CompanyAsync("Other"), "bea", withMailbox: true);
        HttpClient app = App(await KeyAsync(ann)), stranger = App(await KeyAsync(bea));
        long id = await DeliverAsync(ann, "With a picture", Picture);

        JsonElement message = await JsonAsync(app, $"{AppsApi.MailRoot}/messages/{id}");
        Assert.DoesNotContain("\"/api/mail/", message.GetRawText());   // an app cannot open the addresses of the web client
        string body = await app.GetStringAsync($"{AppsApi.MailRoot}/messages/{id}/body");
        Assert.Contains($"{AppsApi.MailRoot}/messages/{id}/cid/", body);

        // a document that stands on its own: the picture is in it, and so is the rule that it may load nothing
        string alone = await app.GetStringAsync($"{AppsApi.MailRoot}/messages/{id}/body?embed=true");
        Assert.Contains("src=\"data:image/png;base64,iVBORw0KGgo", alone);
        Assert.DoesNotContain("/cid/", alone);
        Assert.Contains("http-equiv=\"Content-Security-Policy\"", alone);
        Assert.DoesNotContain("http-equiv", body);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{AppsApi.MailRoot}/messages/{id}")).StatusCode);

        // no cookie, no token against forgery
        string key = Guid.NewGuid().ToString("N");
        var mail = new { key, from = ann.Email, to = new[] { bea.Email }, subject = "From the app", html = "<p>Hello</p>", text = "Hello" };
        for (int attempt = 0; attempt < 2; attempt++)   // the answer to the first one got lost
        {
            HttpResponseMessage sent = await app.PostAsJsonAsync(AppsApi.MailRoot + "/send", mail);
            Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        }

        Assert.Equal(1, await site.WorkAsync((_, db) => db.MailMessages.IgnoreQueryFilters().CountAsync(m => m.Subject == "From the app" && m.TenantId == bea.TenantId)));

        HttpResponseMessage failed = await app.PostAsJsonAsync(AppsApi.MailRoot + "/send", new { key = Guid.NewGuid().ToString("N"), from = "somebody@else.example", to = new[] { bea.Email }, subject = "No", html = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.False(string.IsNullOrEmpty((await failed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()));
    }

    // ---- the copy ------------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_copy_follows_what_arrives_is_read_moves_and_goes()
    {
        User ann = await site.PersonAsync(await site.CompanyAsync("Copy"), "ann", withMailbox: true), bea = await site.PersonAsync(await site.CompanyAsync("Copy too"), "bea", withMailbox: true);
        HttpClient app = App(await KeyAsync(ann));
        var ids = new List<long>();
        for (int i = 0; i < 5; i++)
        {
            ids.Add(await DeliverAsync(ann, $"Message {i}"));
        }

        (long inbox, long trash) = await site.WorkAsync(async (_, db) =>
        {
            List<MailFolder> all = await db.MailFolders.IgnoreQueryFilters().Where(f => f.Mailbox!.OwnerUserId == ann.Id).ToListAsync();
            return (all.Single(f => f.Kind == FolderKind.Inbox).Id, all.Single(f => f.Kind == FolderKind.Trash).Id);
        });

        // the first time: where the folder stands, then its messages, the newest first, in pieces
        JsonElement state = await StateOfAsync(app, inbox);
        Assert.Equal((5, 5), (state.GetProperty("total").GetInt32(), state.GetProperty("unread").GetInt32()));
        string cursor = (await ChangesAsync(app, inbox)).GetProperty("cursor").GetString()!;
        Assert.Equal(state.GetProperty("cursor").GetString(), cursor);
        var loaded = new List<long>();
        string? next = null;
        do
        {
            JsonElement page = await JsonAsync(app, $"{Sync}/folders/{inbox}/messages?size=2&before={next}");
            loaded.AddRange(IdsOf(page));
            next = page.GetProperty("next").GetString();
        }
        while (next is not null);

        Assert.Equal(ids.AsEnumerable().Reverse(), loaded);
        Assert.Empty(IdsOf(await ChangesAsync(app, inbox, cursor)));

        // one action on many messages is one number: nothing is lost between the pieces
        Assert.True((await app.PostAsJsonAsync(AppsApi.MailRoot + "/messages/flags", new { ids, isRead = true })).IsSuccessStatusCode);
        Assert.NotEqual(cursor, (await StateOfAsync(app, inbox)).GetProperty("cursor").GetString());
        var changed = new List<long>();
        bool more;
        do
        {
            JsonElement piece = await ChangesAsync(app, inbox, cursor, "&size=2");
            Assert.All(piece.GetProperty("messages").EnumerateArray(), m => Assert.True(m.GetProperty("isRead").GetBoolean()));
            changed.AddRange(IdsOf(piece));
            cursor = piece.GetProperty("cursor").GetString()!;
            more = piece.GetProperty("more").GetBoolean();
        }
        while (more);

        Assert.Equal(ids, changed);

        // moved away: the number of the messages tells, the ids say which; in the other folder it is new, under the same id
        string there = (await ChangesAsync(app, trash)).GetProperty("cursor").GetString()!;
        Assert.True((await app.PostAsJsonAsync(AppsApi.MailRoot + "/messages/move", new { ids = new[] { ids[1] }, folderId = trash })).IsSuccessStatusCode);
        JsonElement after = await ChangesAsync(app, inbox, cursor);
        Assert.Empty(IdsOf(after));
        Assert.Equal(4, after.GetProperty("total").GetInt32());
        Assert.Equal(ids.Where(i => i != ids[1]), (await JsonAsync(app, $"{Sync}/folders/{inbox}/ids")).GetProperty("ids").EnumerateArray().Select(i => i.GetInt64()));
        Assert.Equal([ids[1]], IdsOf(await ChangesAsync(app, trash, there)));

        // only the last weeks
        string tomorrow = Uri.EscapeDataString(DateTime.UtcNow.AddDays(1).ToString("O"));
        Assert.Equal(0, (await ChangesAsync(app, inbox, cursor, "&from=" + tomorrow)).GetProperty("total").GetInt32());
        Assert.Empty(IdsOf(await JsonAsync(app, $"{Sync}/folders/{inbox}/messages?from={tomorrow}")));

        // a folder that comes from a backup, and a cursor that is none
        cursor = after.GetProperty("cursor").GetString()!;
        Assert.True((await ChangesAsync(app, inbox, "nonsense")).GetProperty("reset").GetBoolean());
        await site.WorkAsync((_, db) => db.MailFolders.IgnoreQueryFilters().Where(f => f.Id == inbox).ExecuteUpdateAsync(s => s.SetProperty(f => f.UidValidity, f => f.UidValidity + 1)));
        JsonElement restored = await ChangesAsync(app, inbox, cursor);
        Assert.True(restored.GetProperty("reset").GetBoolean());
        Assert.False((await ChangesAsync(app, inbox, restored.GetProperty("cursor").GetString())).GetProperty("reset").GetBoolean());

        // the folder of somebody else
        HttpClient stranger = App(await KeyAsync(bea));
        foreach (string call in new[] { "messages", "changes", "ids" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Sync}/folders/{inbox}/{call}")).StatusCode);
        }

        Assert.DoesNotContain(inbox, (await JsonAsync(stranger, Sync + "/state")).GetProperty("folders").EnumerateArray().Select(f => f.GetProperty("id").GetInt64()));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------------------------

    private const string Picture =
        "MIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>See</p><img src=\"cid:pic@app.test\">\r\n"
        + "--b\r\nContent-Type: image/png\r\nContent-ID: <pic@app.test>\r\nContent-Transfer-Encoding: base64\r\n\r\n"
        + "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==\r\n--b--\r\n";

    private Task<long> DeliverAsync(User to, string subject, string content = "Content-Type: text/plain\r\n\r\nText\r\n") => site.WorkAsync(async (services, db) =>
    {
        string raw = $"From: sender@far.example\r\nTo: {to.Email}\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@far.example>\r\nDate: Tue, 07 Oct 2026 10:00:00 +0200\r\n{content}";
        await services.GetRequiredService<MailDelivery>().DeliverAsync(System.Text.Encoding.UTF8.GetBytes(raw), new DeliverySource { EnvelopeRecipients = [to.Email!] });
        return await db.MailMessages.IgnoreQueryFilters().Where(m => m.Subject == subject && m.TenantId == to.TenantId).Select(m => m.Id).SingleAsync();
    });

    private HttpClient App(string key, long? company = null)
    {
        HttpClient app = site.Browser();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (company is long id)
        {
            app.DefaultRequestHeaders.Add(MailApi.CompanyHeader, id.ToString());
        }

        return app;
    }

    private async Task<bool> WorksAsync(string key) => (await App(key).GetAsync(Me)).StatusCode == HttpStatusCode.OK;

    private async Task<string> KeyAsync(User person) => await ConnectAsync(await site.SignedInAsync(person), await StartAsync());

    private async Task<Start> StartAsync()
    {
        HttpResponseMessage answer = await site.Browser().PostAsJsonAsync(MatDeviceSignIn.Root + "/start", new { client = "matmail-desktop", deviceName = "Laptop of Ann" });
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return (await answer.Content.ReadFromJsonAsync<Start>())!;
    }

    private static async Task AllowAsync(HttpClient browser, Start start)
    {
        string page = await browser.GetStringAsync(new Uri(start.VerificationUrl).PathAndQuery);
        HttpResponseMessage allowed = await new PageForm(page, "data-device-question").With("do", "allow").SendAsync(browser);
        Assert.Equal(Devices + "?result=allowed", allowed.Headers.Location!.OriginalString);
    }

    private Task<HttpResponseMessage> PollAsync(Start start) => site.Browser().PostAsJsonAsync(MatDeviceSignIn.Root + "/poll", new { deviceCode = start.DeviceCode });

    private async Task<string> ConnectAsync(HttpClient browser, Start start)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await PollAsync(start)).StatusCode);
        await AllowAsync(browser, start);
        HttpResponseMessage done = await PollAsync(start);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        return (await done.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private static async Task<JsonElement> JsonAsync(HttpClient app, string path)
    {
        HttpResponseMessage answer = await app.GetAsync(path);
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{path}: {(int)answer.StatusCode} {Regex.Replace(await answer.Content.ReadAsStringAsync(), "\\s+", " ")}");
        return await answer.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> StateOfAsync(HttpClient app, long folder)
        => (await JsonAsync(app, Sync + "/state")).GetProperty("folders").EnumerateArray().Single(f => f.GetProperty("id").GetInt64() == folder);

    private static Task<JsonElement> ChangesAsync(HttpClient app, long folder, string? since = null, string more = "")
        => JsonAsync(app, $"{Sync}/folders/{folder}/changes?since={since}{more}");

    private static List<long> IdsOf(JsonElement answer) => answer.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("id").GetInt64()).ToList();
}
