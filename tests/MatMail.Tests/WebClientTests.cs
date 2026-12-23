using System.Globalization;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MimeKit;

namespace MatMail.Tests;

public class MailBodyRendererTests
{
    private static MimeMessage Html(string html)
        => new() { Body = new TextPart("html") { Text = html }, Subject = "x" };

    [Fact]
    public void Scripts_handlers_and_frames_are_removed_and_links_open_elsewhere()
    {
        var renderer = new MailBodyRenderer();
        RenderedBody body = renderer.Render(Html("<p onclick=\"steal()\">Hi <a href=\"https://example.org\">link</a></p><script>alert(1)</script><iframe src=\"https://evil.test\"></iframe>"), 1, allowRemoteImages: false);

        Assert.DoesNotContain("script", body.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", body.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("iframe", body.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("target=\"_blank\"", body.Html);
        Assert.Contains("noopener", body.Html);
    }

    [Fact]
    public void Pictures_from_the_internet_are_blocked_until_allowed()
    {
        var renderer = new MailBodyRenderer();
        MimeMessage message = Html("<img src=\"https://tracker.test/pixel.gif\"><div style=\"background:url(https://tracker.test/bg.png)\">x</div>");

        RenderedBody blocked = renderer.Render(message, 7, allowRemoteImages: false);
        Assert.True(blocked.HasRemoteContent);
        Assert.DoesNotContain("tracker.test", blocked.Html);

        RenderedBody allowed = renderer.Render(message, 7, allowRemoteImages: true);
        Assert.Contains("https://tracker.test/pixel.gif", allowed.Html);
    }

    [Fact]
    public void Inline_pictures_point_at_the_message_and_plain_text_becomes_html()
    {
        var renderer = new MailBodyRenderer();
        RenderedBody inline = renderer.Render(Html("<img src=\"cid:logo123\">"), 42, allowRemoteImages: false);
        Assert.Contains("/api/mail/messages/42/cid/logo123", inline.Html);

        var plain = new MimeMessage { Body = new TextPart("plain") { Text = "Line 1\nSee https://example.org <b>not bold</b>" } };
        RenderedBody text = renderer.Render(plain, 1, allowRemoteImages: false);
        Assert.True(text.WasPlainText);
        Assert.Contains("&lt;b&gt;", text.Html);
        Assert.Contains("<a", text.Html);
    }

    [Fact]
    public void Attachments_are_listed_and_inline_images_are_not()
    {
        var builder = new BodyBuilder { HtmlBody = "<p>See <img src=\"cid:pic\"></p>", TextBody = "See attached" };
        MimeEntity picture = builder.LinkedResources.Add("pic.png", new byte[] { 1, 2, 3 }, ContentType.Parse("image/png"));
        picture.ContentId = "pic";
        builder.Attachments.Add("report.pdf", new byte[] { 1, 2, 3, 4, 5 }, ContentType.Parse("application/pdf"));
        MimeMessage message = new() { Body = builder.ToMessageBody() };

        var renderer = new MailBodyRenderer();
        AttachmentInfo attachment = Assert.Single(renderer.GetAttachments(message));
        Assert.Equal("report.pdf", attachment.FileName);
        Assert.Equal(5, attachment.Size);
        Assert.NotNull(renderer.FindByContentId(message, "<pic>"));
        Assert.NotNull(renderer.FindAttachment(message, 0));
    }

    [Fact]
    public void The_print_page_has_a_header_the_body_and_only_its_own_script()
    {
        var renderer = new MailBodyRenderer();
        RenderedBody body = renderer.Render(Html("<p>Dear all</p><script>steal()</script><img src=\"cid:logo\">"), 5, allowRemoteImages: false);
        var rows = new List<PrintRow>
        {
            new("From", "Anna <anna@partner.test>"),
            new("Cc", string.Empty),
            new("Attachments", "plan.pdf (12 KB)"),
        };

        string page = MailBodyRenderer.BuildPrintDocument(body, "Offer <2026>", rows, "Print", "Close", "en", "abc123=");

        Assert.Contains("<title>Offer &lt;2026&gt;</title>", page);
        Assert.Contains("<h1>Offer &lt;2026&gt;</h1>", page);
        Assert.Contains("<th>From</th><td>Anna &lt;anna@partner.test&gt;</td>", page);
        Assert.Contains("<th>Attachments</th><td>plan.pdf (12 KB)</td>", page);
        Assert.DoesNotContain("<th>Cc</th>", page);           // an empty line is left out
        Assert.Contains("<p>Dear all</p>", page);
        Assert.Contains("/api/mail/messages/5/cid/logo", page);
        Assert.DoesNotContain("steal()", page);                 // the mail cannot bring a script along

        // Exactly one script, the page's own, carrying the nonce that the Content-Security-Policy names.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "<script", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Contains("<script nonce=\"abc123=\">", page);
        Assert.Contains("window.print()", page);
        Assert.Contains("lang=\"en\"", page);
    }

    [Fact]
    public void The_text_stands_at_the_edge_of_the_reader_and_under_the_header_of_the_print_page()
    {
        RenderedBody body = new MailBodyRenderer().Render(Html("<p>Dear all</p>"), 1, allowRemoteImages: false);

        // In the reader the frame itself stands at the edge of the subject; only a mail on its own paper needs room around the text.
        string reader = MailBodyRenderer.BuildDocument(body);
        Assert.Contains("#mm-body{padding:14px 0}", reader);
        Assert.Contains("html.mm-paper #mm-body{padding:14px 18px}", reader);
        Assert.DoesNotContain("}#mm-body{padding:14px 18px}", reader);

        // The print page fills its window: header and text have the same margin, and the later rule is the one that counts.
        string print = MailBodyRenderer.BuildPrintDocument(body, "Offer", [], "Print", "Close", "en", "n");
        Assert.Contains(".mm-print-head{padding:16px 18px 6px", print);
        Assert.True(print.IndexOf("}#mm-body{padding:14px 18px}", StringComparison.Ordinal) > print.IndexOf("#mm-body{padding:14px 0}", StringComparison.Ordinal));
    }
}

/// <summary>The texts the page hands over to the scripts of the client.</summary>
public partial class ClientTextTests
{
    private static readonly string[] Languages = ["en-US", "de-DE"];

    private static IReadOnlyDictionary<string, string> Texts(string language)
    {
        CultureInfo before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(language);
        try
        {
            using ServiceProvider services = new ServiceCollection().AddLogging().AddLocalization(o => o.ResourcesPath = "Resources").BuildServiceProvider();
            var page = new Pages.Mail.IndexModel(new CurrentUser(), services.GetRequiredService<IStringLocalizer<SharedResource>>());
            page.OnGet(null);
            return page.Texts;
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    private static string Scripts()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MatMail.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The repository root was not found.");
        }

        return string.Join('\n', Directory.EnumerateFiles(Path.Combine(root, "src", "MatMail", "wwwroot", "js"), "mail-*.js").Select(File.ReadAllText));
    }

    [GeneratedRegex("""(?<![\w.])(?:App\.)?(?:T|text)\("(\w+)"[,)]""")]
    private static partial Regex Named();

    /// <summary>A call that chooses, T(shared ? "sharedMailboxes" : "otherMailboxes"), and the tables such a call looks into, ACCESS_TEXT = { Read: "accessRead" }.</summary>
    [GeneratedRegex("""(?:(?<![\w.])(?:App\.)?(?:T|text)\((?!")|_TEXT = )(?:\{[^}]*\}|\([^)]*\)|[^,()\n{}])+""")]
    private static partial Regex Choosing();

    [GeneratedRegex("[?:|] ?\"(\\w+)\"")]
    private static partial Regex Chosen();

    [GeneratedRegex("""App\.count\("(\w+)",""")]
    private static partial Regex Counted();

    /// <summary>A key that is missing would be shown as it is: "markAllRead".</summary>
    [Fact]
    public void Every_text_a_script_asks_for_is_handed_over()
    {
        IReadOnlyDictionary<string, string> texts = Texts("en-US");
        string scripts = Scripts();
        string[] chosen = Choosing().Matches(scripts).SelectMany(m => Chosen().Matches(m.Value)).Select(m => m.Groups[1].Value).ToArray();
        string[] asked = Named().Matches(scripts).Select(m => m.Groups[1].Value).Concat(chosen).Distinct().ToArray();

        Assert.True(asked.Length > 100, $"only {asked.Length} texts found in the scripts");
        Assert.Superset(new HashSet<string> { "sharedMailboxes", "accessRead", "reportSpam", "belongsNoLonger" }, chosen.ToHashSet());
        Assert.DoesNotContain(asked, key => !texts.ContainsKey(key));
        Assert.Empty(Written().Matches(scripts).Select(m => m.Value));
    }

    /// <summary>A word that stands in a script itself is English in every language.</summary>
    [GeneratedRegex("""(?:\b(?:text|title|label|ok|placeholder)|"(?:aria-label|data-tip|title|placeholder)"): "[A-Za-z][^"]*"|\b(?:toast|confirm|promptDialog)\("[A-Za-z][^"]*["]""")]
    private static partial Regex Written();

    [Fact]
    public void What_is_counted_has_a_text_for_one_and_one_for_several()
    {
        string[] counted = Counted().Matches(Scripts()).Select(m => m.Groups[1].Value).Distinct().ToArray();
        Assert.Contains("attachmentsCount", counted);
        Assert.Contains("messagesCount", counted);

        foreach (string language in Languages)
        {
            IReadOnlyDictionary<string, string> texts = Texts(language);
            foreach (string key in counted)
            {
                Assert.Contains("{0}", texts[key]);
                Assert.DoesNotContain("{0}", texts[key + "One"]);
                Assert.NotEqual(texts[key], texts[key + "One"]);
            }

            // No half-way houses: "message(s)", "Nachricht/en", "Datei(en)".
            Assert.Empty(texts.Where(t => HalfPlural().IsMatch(t.Value)).Select(t => t.Value));
        }
    }

    [GeneratedRegex(@"\w\((s|es|en|e|n)\)|\w/(s|en|n)\b")]
    private static partial Regex HalfPlural();

    [Fact]
    public void The_buttons_say_what_they_do_and_the_words_are_german()
    {
        IReadOnlyDictionary<string, string> german = Texts("de-DE"), english = Texts("en-US");

        Assert.Equal("Suchen", german["searchButton"]);
        Assert.Equal("Archivieren", german["archiveAction"]);
        Assert.Equal("Verwerfen", german["discard"]);
        Assert.Equal("Signatur: {0}", german["signatureIs"]);
        Assert.Equal("1 Anhang", german["attachmentsCountOne"]);
        Assert.Equal("{0} Anhänge", german["attachmentsCount"]);
        Assert.Equal("Nachricht gesendet.", german["outboxSentOne"]);
        Assert.Equal("Entwurf gespeichert.", german["outboxSavedOne"]);

        // What reads the same in both languages is a word German has taken over; anything else was forgotten.
        Assert.Equal(["Bcc", "Cc", "Link", "OK", "Spam"], english.Where(t => t.Value == german[t.Key]).Select(t => t.Value).Distinct().Order(StringComparer.Ordinal));

        // A placeholder that is lost in the translation would be a hole in the sentence.
        Assert.Empty(english.Where(t => Placeholders(t.Value) != Placeholders(german[t.Key])).Select(t => t.Key));
        static string Placeholders(string text) => string.Concat(Regex.Matches(text, @"\{\d\}").Select(m => m.Value).Order());
    }
}

public class ComposeTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private Seed _seed = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(c => c.Server.MaxUploadMb = 5);
        _seed = await _host.SeedAsync();
        AppInfo.DataDir = Path.Combine(Path.GetTempPath(), "matmail-test-data-" + Guid.NewGuid().ToString("N"));
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<(MailUser User, IServiceScope Scope)> ScopeAsync(User user)
    {
        IServiceScope scope = _host.ScopeAs(user);
        var access = scope.ServiceProvider.GetRequiredService<MailAccessService>();
        MailUser? mailUser = await access.AuthenticateAsync(user.Username, "Test-Passw0rd!", "127.0.0.1");
        Assert.NotNull(mailUser);
        return (mailUser, scope);
    }

    [DbFact]
    public async Task Send_delivers_locally_saves_a_copy_and_marks_the_original_answered()
    {
        (MailUser alice, IServiceScope aliceScope) = await ScopeAsync(_seed.Alice);
        using (aliceScope)
        {
            var db = aliceScope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            var folders = aliceScope.ServiceProvider.GetRequiredService<FolderService>();
            var store = aliceScope.ServiceProvider.GetRequiredService<MailStore>();
            MailFolder inbox = (await folders.FindByKindAsync(_seed.AliceMailbox.Id, FolderKind.Inbox))!;
            MailMessage original = await store.AddAsync(inbox.Id, new NewMessage(RawMail.Build("Bob <bob@example.test>", "alice@example.test", "Lunch?", "Are you free?")));

            ComposeModel? reply = await aliceScope.ServiceProvider.GetRequiredService<ComposeService>().PrepareReplyAsync(alice, original.Id, "reply");
            Assert.NotNull(reply);
            Assert.Equal("Re: Lunch?", reply.Subject);
            Assert.Equal(new[] { "Bob <bob@example.test>" }, reply.To);
            Assert.Equal("alice@example.test", reply.From);
            Assert.Contains("Are you free?", reply.Html);
            Assert.Equal(original.Id, reply.ReplyToMessageId);

            reply.Html = "<p>Yes, at noon!</p>" + reply.Html;
            ComposeResult result = await aliceScope.ServiceProvider.GetRequiredService<ComposeService>().SendAsync(alice, reply);
            Assert.True(result.Ok, result.Error);

            db.ChangeTracker.Clear();
            Assert.True((await db.MailMessages.AsNoTracking().FirstAsync(m => m.Id == original.Id)).IsAnswered);
            Assert.Equal(1, await db.MailMessages.CountAsync(m => m.MailboxId == _seed.BobMailbox.Id && m.Subject == "Re: Lunch?"));
            Assert.Equal(1, await db.MailMessages.CountAsync(m => m.MailboxId == _seed.AliceMailbox.Id && m.Folder!.Kind == FolderKind.Sent));

            MailMessage delivered = await db.MailMessages.AsNoTracking().FirstAsync(m => m.MailboxId == _seed.BobMailbox.Id);
            Assert.Equal("<" + original.MessageIdHeader?.Trim('<', '>') + ">", delivered.InReplyTo);
            Assert.Equal(original.ThreadKey, delivered.ThreadKey);
        }
    }

    /// <summary>Uploads are thrown away after a day; a draft may wait longer, in a window or in the outbox of a device.</summary>
    [DbFact]
    public async Task An_attachment_that_is_gone_is_said_when_saving_as_when_sending()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            var model = new ComposeModel { From = "alice@example.test", To = ["bob@example.test"], Subject = "Plan", AttachmentIds = [Guid.NewGuid().ToString("N")] };
            const string gone = "An attachment is no longer available. Please add it again.";

            Assert.Equal((false, gone), await ErrorAsync(compose.SendAsync(alice, model)));
            Assert.Equal((false, gone), await ErrorAsync(compose.SaveDraftAsync(alice, model)));
        }

        static async Task<(bool Ok, string? Error)> ErrorAsync(Task<ComposeResult> work)
        {
            ComposeResult result = await work;
            return (result.Ok, result.Error);
        }
    }

    [DbFact]
    public async Task Sending_as_an_address_without_the_right_is_refused()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            ComposeResult result = await scope.ServiceProvider.GetRequiredService<ComposeService>().SendAsync(alice, new ComposeModel
            {
                From = "bob@example.test",
                To = { "someone@outside.test" },
                Subject = "Spoofed",
                Html = "<p>x</p>",
            });

            Assert.False(result.Ok);
        }
    }

    [DbFact]
    public async Task Drafts_are_replaced_on_every_save_and_open_with_their_attachments()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            var staging = scope.ServiceProvider.GetRequiredService<AttachmentStaging>();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

            StagedAttachment staged = await staging.SaveAsync(alice.UserId, "notes.txt", "text/plain", new MemoryStream("hello"u8.ToArray()), 1024);
            var model = new ComposeModel { From = "alice@example.test", To = { "bob@example.test" }, Subject = "Draft", Html = "<p>First</p>", AttachmentIds = { staged.Id } };

            ComposeResult first = await compose.SaveDraftAsync(alice, model);
            Assert.True(first.Ok);
            model.DraftId = first.DraftId;
            model.Html = "<p>Second</p>";
            ComposeResult second = await compose.SaveDraftAsync(alice, model);
            Assert.NotEqual(first.DraftId, second.DraftId);

            Assert.Equal(1, await db.MailMessages.CountAsync(m => m.IsDraft));

            ComposeModel? reopened = await compose.OpenDraftAsync(alice, second.DraftId!.Value);
            Assert.NotNull(reopened);
            Assert.Contains("Second", reopened.Html);
            Assert.Equal("notes.txt", Assert.Single(reopened.Attachments).FileName);

            await compose.DiscardDraftAsync(alice, second.DraftId.Value);
            Assert.False(await db.MailMessages.AnyAsync(m => m.IsDraft));
        }
    }

    /// <summary>The connection is cut while the server works: the client has no answer and sends the message again as soon as it is back.</summary>
    [DbFact]
    public async Task A_message_whose_answer_got_lost_is_not_sent_a_second_time()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var staging = scope.ServiceProvider.GetRequiredService<AttachmentStaging>();
            StagedAttachment staged = await staging.SaveAsync(alice.UserId, "plan.txt", "text/plain", new MemoryStream("plan"u8.ToArray()), 1024);
            var model = new ComposeModel
            {
                Key = NewKey(), From = "alice@example.test", To = { "bob@example.test", "friend@outside.test" }, Subject = "Once", Html = "<p>x</p>", AttachmentIds = { staged.Id },
            };

            ComposeResult[] tries = await Task.WhenAll(SendAsync(model), SendAsync(model));   // the first one is still running when the second one starts
            ComposeResult later = await SendAsync(model);

            Assert.All(tries.Append(later), t => Assert.True(t.Ok, t.Error));
            Assert.Equal((1, 1, 1), await CountAsync("Once"));

            model.Key = NewKey();
            model.AttachmentIds.Clear();
            Assert.True((await SendAsync(model)).Ok);
            Assert.Equal((2, 2, 2), await CountAsync("Once"));   // written on after a try: another message
        }

        async Task<ComposeResult> SendAsync(ComposeModel model)
        {
            using IServiceScope request = _host.ScopeAs(_seed.Alice);
            return await request.ServiceProvider.GetRequiredService<ComposeService>().SendAsync(alice, model);
        }

        async Task<(int Received, int Sent, int Queued)> CountAsync(string subject)
        {
            using IServiceScope check = _host.ScopeAs(_seed.Alice);
            var db = check.ServiceProvider.GetRequiredService<MatMailDbContext>();
            return (await db.MailMessages.CountAsync(m => m.MailboxId == _seed.BobMailbox.Id && m.Subject == subject),
                await db.MailMessages.CountAsync(m => m.MailboxId == _seed.AliceMailbox.Id && m.Folder!.Kind == FolderKind.Sent && m.Subject == subject),
                await db.OutboundMessages.CountAsync(m => m.Subject == subject));
        }
    }

    [DbFact]
    public async Task A_draft_whose_answer_got_lost_is_replaced_and_goes_when_the_message_is_sent()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            var model = new ComposeModel { Key = NewKey(), From = "alice@example.test", To = { "bob@example.test" }, Subject = "Draft", Html = "<p>First</p>" };

            Assert.True((await compose.SaveDraftAsync(alice, model)).Ok);
            model.Html = "<p>Second</p>";
            ComposeResult second = await compose.SaveDraftAsync(alice, model);   // the number of the first one never arrived
            Assert.Equal(second.DraftId, (await db.MailMessages.AsNoTracking().SingleAsync(m => m.IsDraft)).Id);

            Assert.True((await compose.SendAsync(alice, model)).Ok);
            Assert.False(await db.MailMessages.AnyAsync(m => m.IsDraft));
        }
    }

    /// <summary>The window finds its signature and the quote by their marks: without them another sender adds a second signature below the quote.</summary>
    [DbFact]
    public async Task A_draft_that_is_opened_again_keeps_the_marks_of_its_signature_and_its_quote_and_no_others()
    {
        const string signature = "<div class=\"mm-signature\" data-signature-id=\"7\">-- <br>Alice</div>", header = "<div class=\"mm-quote-header\">Bob:</div>";
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            string foreign = "<blockquote class=\"mm-quote mat-dialog\" data-signature=\"x\"><p onclick=\"x()\">Hello</p></blockquote>";
            ComposeResult saved = await compose.SaveDraftAsync(alice, new ComposeModel { From = "alice@example.test", Subject = "Marks", Html = "<p>Text</p>" + signature + header + foreign });

            string html = (await compose.OpenDraftAsync(alice, saved.DraftId!.Value))!.Html;
            Assert.Contains(signature, html);
            Assert.Contains(header + "<blockquote class=\"mm-quote\"><p>Hello</p></blockquote>", html);
        }
    }

    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAoAAAAKCAYAAACNMs+9AAAAFUlEQVR42mNk+M9Qz0AEYBxVSF+FAAhKDveksOjmAAAAAElFTkSuQmCC";

    /// <summary>The newest message of that mailbox in the folder of this kind, as it is stored.</summary>
    private static async Task<MimeMessage> StoredAsync(IServiceScope scope, long mailboxId, FolderKind kind)
    {
        long id = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().MailMessages.IgnoreQueryFilters()
            .Where(m => m.MailboxId == mailboxId && m.Folder!.Kind == kind).OrderByDescending(m => m.Id).Select(m => m.Id).FirstAsync();
        byte[] raw = (await scope.ServiceProvider.GetRequiredService<MailStore>().GetRawAsync(id))!;
        return await MimeMessage.LoadAsync(new MemoryStream(raw));
    }

    private static async Task<long> ArriveAsync(IServiceScope scope, long mailboxId, byte[] raw)
    {
        MailFolder inbox = (await scope.ServiceProvider.GetRequiredService<FolderService>().FindByKindAsync(mailboxId, FolderKind.Inbox))!;
        return (await scope.ServiceProvider.GetRequiredService<MailStore>().AddAsync(inbox.Id, new NewMessage(raw))).Id;
    }

    /// <summary>What the window has of a draft is all there is: the next save replaces the only copy, and what was not opened again is gone.</summary>
    [DbFact]
    public async Task A_draft_that_is_opened_again_has_its_pictures_and_every_attachment()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            var staging = scope.ServiceProvider.GetRequiredService<AttachmentStaging>();
            byte[] proof = RawMail.Build("a@outside.test", "b@outside.test", "Proof", "Important");
            StagedAttachment mail = await staging.SaveAsync(alice.UserId, "Proof.eml", "message/rfc822", new MemoryStream(proof), long.MaxValue);
            StagedAttachment plan = await staging.SaveAsync(alice.UserId, "plan.txt", "text/plain", new MemoryStream("plan"u8.ToArray()), long.MaxValue);
            const string picture = "<img src=\"data:image/png;base64," + Png + "\">";
            var model = new ComposeModel
            {
                Key = NewKey(), From = "alice@example.test", To = { "bob@example.test" }, Subject = "Damage", Html = $"<p>Look: {picture}</p>", AttachmentIds = { mail.Id, plan.Id },
            };

            for (int round = 0; round < 2; round++)
            {
                ComposeResult saved = await compose.SaveDraftAsync(alice, model);
                Assert.True(saved.Ok, saved.Error);
                model = (await compose.OpenDraftAsync(alice, saved.DraftId!.Value))!;
                Assert.Contains(picture, model.Html);
                Assert.Equal(["Proof.eml", "plan.txt"], model.Attachments.Select(a => a.FileName).Order(StringComparer.Ordinal));
            }

            Assert.True((await compose.SendAsync(alice, model)).Ok);
            MimeMessage received = await StoredAsync(scope, _seed.BobMailbox.Id, FolderKind.Inbox);
            Assert.Single(received.BodyParts, p => p.ContentType.IsMimeType("image", "png"));
            Assert.Equal("Proof", received.Attachments.OfType<MessagePart>().Single().Message!.Subject);
            Assert.Single(received.Attachments.OfType<MimePart>(), a => a.FileName == "plan.txt");
        }
    }

    /// <summary>A photo in the text goes along like an attached one. A picture from the internet does not: the window would load it, and its sender would know.</summary>
    [DbFact]
    public async Task A_message_is_forwarded_with_the_pictures_in_its_text()
    {
        static string Picture(string name, string id) => $"--r\r\nContent-Type: image/png; name=\"{name}\"\r\nContent-ID: <{id}>\r\nContent-Disposition: inline; filename=\"{name}\"\r\n"
            + $"Content-Transfer-Encoding: base64\r\n\r\n{Png}\r\n";
        const string html = "<p>Look:<img src=\"cid:photo%401\"><img src=\"cid:gone\"><img src=\"https://tracker.test/x.png\"></p>";
        string raw = "From: c@outside.test\r\nTo: alice@example.test\r\nSubject: Damage\r\nMIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=\"r\"\r\n\r\n"
            + $"--r\r\nContent-Type: text/html; charset=utf-8\r\n\r\n{html}\r\n" + Picture("damage.png", "photo@1") + Picture("loose.png", "loose") + "--r--\r\n";

        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            long id = await ArriveAsync(scope, _seed.AliceMailbox.Id, System.Text.Encoding.UTF8.GetBytes(raw));

            ComposeModel forward = (await compose.PrepareReplyAsync(alice, id, "forward"))!;
            Assert.Contains("<p>Look:<img src=\"data:image/png;base64," + Png + "\"></p>", forward.Html);
            Assert.Equal("loose.png", Assert.Single(forward.Attachments).FileName);   // nothing in the text shows it

            forward.To = ["bob@example.test"];
            Assert.True((await compose.SendAsync(alice, forward)).Ok);
            MimeMessage received = await StoredAsync(scope, _seed.BobMailbox.Id, FolderKind.Inbox);
            Assert.Equal(2, received.BodyParts.Count(p => p.ContentType.IsMimeType("image", "png")));

            Assert.DoesNotContain("<img", (await compose.PrepareReplyAsync(alice, id, "reply"))!.Html);   // an answer quotes the words
        }
    }

    /// <summary>The pictures get into the text after it was cleaned: what the sender wrote as the type of one must not end up in the page as more than that.</summary>
    [DbTheory]
    [InlineData("image/png\" onerror=\"alert(1)")]
    [InlineData("image/\"><script>alert(1)</script>")]
    [InlineData("image/svg+xml\"onload=\"alert(1)")]
    [InlineData("image/png'><b onclick=alert(1)>")]
    [InlineData("\"image/png\\\" onerror=\\\"alert(1)\"")]
    public async Task The_type_of_a_picture_brings_nothing_into_the_page(string type)
    {
        string raw = "From: c@outside.test\r\nTo: alice@example.test\r\nSubject: Picture\r\nMIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=\"r\"\r\n\r\n"
            + $"--r\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>Look:<img src=\"cid:p\"></p>\r\n--r\r\nContent-Type: {type}\r\nContent-ID: <p>\r\nContent-Transfer-Encoding: base64\r\n\r\n{Png}\r\n--r--\r\n";
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            long id = await ArriveAsync(scope, _seed.AliceMailbox.Id, System.Text.Encoding.UTF8.GetBytes(raw));
            string html = (await scope.ServiceProvider.GetRequiredService<ComposeService>().PrepareReplyAsync(alice, id, "forward"))!.Html!;
            Assert.Contains("Look:", html);
            Assert.DoesNotContain("alert", html);
        }
    }

    /// <summary>A picture can also be the background of a table or the mark of a list. The page would load it, and the sender would know that somebody reads.</summary>
    [DbTheory]
    [InlineData("reply")]
    [InlineData("forward")]
    public async Task A_quoted_message_loads_nothing_from_the_internet(string mode)
    {
        const string html = """
            <table background="https://tracker.test/1.png"><tr><td background="https://tracker.test/2.png" style="padding:4px;background:#eee url(https://tracker.test/3.png)">Offer</td></tr></table>
            <p style="color:#336699;background-image:URL('//tracker.test/4.png')">Blue</p><ul style="list-style:square url(https://tracker.test/5.png)"><li>One</li></ul>
            <div style="border:1px solid;border-image:u\72l(https://tracker.test/6.png) 30">Frame</div><a style="background:url(https://tracker.test/7.png)" href="https://shop.test/offer">Shop</a>
            <span style="background-image:image-set('https://tracker.test/8.png' 1x)">Set</span><img src="cid:logo" srcset="https://tracker.test/9.png 2x" lowsrc="https://tracker.test/10.png">
            """;
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var mail = new BodyBuilder { HtmlBody = html };
            mail.LinkedResources.Add("logo.png", Convert.FromBase64String(Png), new ContentType("image", "png")).ContentId = "logo";
            var message = new MimeMessage([MailboxAddress.Parse("shop@outside.test")], [MailboxAddress.Parse("alice@example.test")], "Offer", mail.ToMessageBody());
            using var raw = new MemoryStream();
            await message.WriteToAsync(raw);
            long id = await ArriveAsync(scope, _seed.AliceMailbox.Id, raw.ToArray());

            string quoted = (await scope.ServiceProvider.GetRequiredService<ComposeService>().PrepareReplyAsync(alice, id, mode))!.Html!;
            Assert.DoesNotContain("tracker.test", quoted);
            Assert.Contains("href=\"https://shop.test/offer\"", quoted);   // a link loads nothing
            Assert.Contains("padding: 4px", quoted);
            Assert.Contains("rgba(51, 102, 153, 1)", quoted);
            Assert.Equal(mode == "forward", quoted.Contains("src=\"data:image/png;base64," + Png));
        }
    }

    /// <summary>A sender can call himself anything, another address included: the answer goes to the one address the window shows.</summary>
    [DbTheory]
    [InlineData("\"info@example.test via Portal\" <bob@example.test>")]
    [InlineData("\"info@example.test, Bob\" <bob@example.test>")]
    [InlineData("\"info@example.test - Portal\" <bob@example.test>")]
    [InlineData("\"Portal info@example.test\" <bob@example.test>")]
    [InlineData("\"Sommer; Bob\" <bob@example.test>")]
    [InlineData("\"Bob (planning\" <bob@example.test>")]
    [InlineData("\"Holzmann \\\\ Sommer\" <bob@example.test>")]
    [InlineData("\"Max \\\"Maxi\\\" Kunde\" <bob@example.test>")]
    [InlineData("\"Kunde <Verkauf>\" <bob@example.test>")]
    [InlineData("Bob <bob@example.test>")]
    public async Task An_answer_goes_to_the_address_of_the_sender_whatever_the_name_says(string from)
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            long id = await ArriveAsync(scope, _seed.AliceMailbox.Id, RawMail.Build(from, "alice@example.test", "Question", "x"));
            ComposeModel reply = (await compose.PrepareReplyAsync(alice, id, "reply"))!;
            ComposeResult saved = await compose.SaveDraftAsync(alice, reply);
            reply = (await compose.OpenDraftAsync(alice, saved.DraftId!.Value))!;
            ComposeResult sent = await compose.SendAsync(alice, reply);
            Assert.True(sent.Ok, sent.Error);

            MailboxAddress to = Assert.Single((await StoredAsync(scope, _seed.AliceMailbox.Id, FolderKind.Sent)).To.Mailboxes);
            Assert.Equal((MailboxAddress.Parse(from).Name, "bob@example.test"), (to.Name, to.Address));
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            Assert.Equal([_seed.BobMailbox.Id], await db.MailMessages.Where(m => m.Subject == "Re: Question" && m.Folder!.Kind == FolderKind.Inbox).Select(m => m.MailboxId).ToListAsync());
        }
    }

    /// <summary>"Message sent." has to be true for everybody in the window: with a recipient that is no address nothing goes out.</summary>
    [DbTheory]
    [InlineData("\"bob@example.test")]
    [InlineData("(bob@example.test)")]
    [InlineData("bob@exam_ple.test")]
    [InlineData("'bob@example.test'")]
    [InlineData("bob@example..test")]
    [InlineData("bob@example.test/")]
    [InlineData("bob\u200B@example.test")]
    [InlineData("*@example.test")]
    [InlineData("Bob <bob@example.test> info@example.test")]
    public async Task A_message_with_a_recipient_that_is_no_address_is_not_sent(string wrong)
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            var model = new ComposeModel { Key = NewKey(), From = "alice@example.test", To = { "bob@example.test" }, Cc = { wrong }, Subject = "Both", Html = "<p>x</p>" };

            ComposeResult result = await compose.SendAsync(alice, model);
            Assert.Equal((false, $"“{wrong}” is not a valid e-mail address."), (result.Ok, result.Error));
            Assert.False(await db.MailMessages.AnyAsync(m => m.Subject == "Both"));

            Assert.True((await compose.SaveDraftAsync(alice, model)).Ok);   // somebody is still writing it
        }
    }

    /// <summary>Somebody closes the window and finishes the message later: a recipient that is still wrong stands there, or the message goes to the others alone.</summary>
    [DbFact]
    public async Task A_draft_keeps_a_recipient_that_is_no_address()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var compose = scope.ServiceProvider.GetRequiredService<ComposeService>();
            string[] to = ["Bob <bob@example.test>", "miriam@exam_ple.test", "\"info@example.test"], cc = ["Jörg Müller, Büro", "carl@example..test"], bcc = ["(carla@example.test)", "carla@example.test (Carla)"];
            var model = new ComposeModel { Key = NewKey(), From = "alice@example.test", To = [.. to], Cc = [.. cc], Bcc = [.. bcc], Subject = "Later", Html = "<p>x</p>" };
            for (int round = 0; round < 2; round++)
            {
                ComposeResult saved = await compose.SaveDraftAsync(alice, model);
                Assert.True(saved.Ok, saved.Error);
                model = (await compose.OpenDraftAsync(alice, saved.DraftId!.Value))!;
                Assert.Equal((IEnumerable<string>)to, model.To);
                Assert.Equal((IEnumerable<string>)cc, model.Cc);
                Assert.Equal((IEnumerable<string>)bcc, model.Bcc);
            }

            Assert.Equal("“miriam@exam_ple.test” is not a valid e-mail address.", (await compose.SendAsync(alice, model)).Error);
            (model.To, model.Cc, model.Bcc) = ([to[0]], [], []);
            Assert.True((await compose.SendAsync(alice, model)).Ok);
            Assert.Equal("Bob <bob@example.test>", (await StoredAsync(scope, _seed.BobMailbox.Id, FolderKind.Inbox)).To.ToString().Replace("\"", string.Empty));
        }
    }

    /// <summary>Whoever writes to info@ and names Alice, too, gets the answer of info@: her colleagues see it there.</summary>
    [DbFact]
    public async Task An_answer_comes_from_the_mailbox_the_message_was_opened_in()
    {
        using (IServiceScope admin = _host.Scope())
        {
            var db = admin.ServiceProvider.GetRequiredService<MatMailDbContext>();
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = _seed.Tenant.Id, MailboxId = _seed.Info.Id, UserId = _seed.Alice.Id, Access = MailboxAccess.Send });
            await db.SaveChangesAsync();
        }

        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            Assert.Equal("info@example.test", await SenderAsync(_seed.Info.Id, "info@example.test", "alice@example.test"));
            Assert.Equal("info@example.test", await SenderAsync(_seed.Info.Id, "somebody@outside.test", "alice@example.test"));
            Assert.Equal("alice@example.test", await SenderAsync(_seed.AliceMailbox.Id, "info@example.test", "alice@example.test"));
            Assert.Equal("info@example.test", await SenderAsync(_seed.AliceMailbox.Id, "info@example.test", null));   // moved there by hand
            Assert.Equal("alice@example.test", await SenderAsync(_seed.AliceMailbox.Id, "somebody@outside.test", null));
        }

        async Task<string> SenderAsync(long mailbox, string to, string? cc)
        {
            long id = await ArriveAsync(scope, mailbox, RawMail.Build("c@outside.test", to, "Question", "x", cc: cc));
            return (await scope.ServiceProvider.GetRequiredService<ComposeService>().PrepareReplyAsync(alice, id, "reply"))!.From;
        }
    }

    /// <summary>A double click, a held key, a list that is older than what the phone did: the page says "Moved to the trash." both times, and that is where it lies.</summary>
    [DbFact]
    public async Task Deleting_a_message_twice_leaves_it_in_the_trash()
    {
        (_, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var store = scope.ServiceProvider.GetRequiredService<MailStore>();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            long id = await ArriveAsync(scope, _seed.AliceMailbox.Id, RawMail.Build("c@outside.test", "alice@example.test", "Twice", "x"));

            Assert.Equal(1, await store.DeleteAsync([id]));
            Assert.Equal(0, await store.DeleteAsync([id]));
            Assert.Equal(FolderKind.Trash, await db.MailMessages.Where(m => m.Id == id).Select(m => m.Folder!.Kind).SingleAsync());

            Assert.Equal(1, await store.DeleteAsync([id], permanent: true));
            Assert.False(await db.MailMessages.AnyAsync(m => m.Id == id));
        }
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");

    [DbFact]
    public async Task Contact_suggestions_know_the_directory_and_past_correspondents()
    {
        (MailUser alice, IServiceScope scope) = await ScopeAsync(_seed.Alice);
        using (scope)
        {
            var store = scope.ServiceProvider.GetRequiredService<MailStore>();
            MailFolder inbox = (await scope.ServiceProvider.GetRequiredService<FolderService>().FindByKindAsync(_seed.AliceMailbox.Id, FolderKind.Inbox))!;
            await store.AddAsync(inbox.Id, new NewMessage(RawMail.Build("Carla Contact <carla@elsewhere.test>", "alice@example.test", "Hi", "x")));

            var contacts = scope.ServiceProvider.GetRequiredService<ContactService>();
            Assert.Contains(await contacts.SuggestAsync(alice, "bob"), c => c.Address == "bob@example.test");
            Assert.Contains(await contacts.SuggestAsync(alice, "carl"), c => c.Address == "carla@elsewhere.test");
            Assert.Empty(await contacts.SuggestAsync(alice, "nobody-like-this"));

            await store.AddAsync(inbox.Id, new NewMessage(RawMail.Build("Max <max_muster@elsewhere.test>", "alice@example.test", "Hi", "x")));
            Assert.Contains(await contacts.SuggestAsync(alice, "max_m"), c => c.Address == "max_muster@elsewhere.test");
            Assert.Empty(await contacts.SuggestAsync(alice, "carl_"));   // a letter like any other, not one for all
        }
    }
}
