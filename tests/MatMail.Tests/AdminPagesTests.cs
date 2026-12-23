using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The ways between the pages of a company: a number is that of the list it opens, whoever comes from a page goes back to one they may open, and what could
/// not be done is said where somebody waits for it.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class AdminPagesTests(PlatformFactory site) : PeoplePagesFixture(site), IClassFixture<PlatformFactory>
{
    // ---- mail nobody could be found for ----------------------------------------------------------------------------------------------------

    /// <summary>A message in a folder of "Unassigned".</summary>
    private Task<long> LostAsync(long company, string subject, string recipients, FolderKind kind = FolderKind.Inbox) => WorkAsync(async (services, db) =>
    {
        Mailbox unassigned = await services.GetRequiredService<MailboxService>().GetUnassignedMailboxAsync(company);
        long folder = await db.MailFolders.IgnoreQueryFilters().Where(f => f.MailboxId == unassigned.Id && f.Kind == kind).Select(f => f.Id).SingleAsync();
        long uid = 1 + (await db.MailMessages.IgnoreQueryFilters().Where(m => m.FolderId == folder).MaxAsync(m => (long?)m.Uid) ?? 0);
        var message = new MailMessage
        {
            TenantId = company, MailboxId = unassigned.Id, FolderId = folder, Uid = uid, Subject = subject, EnvelopeRecipients = recipients, ReceivedDate = DateTime.UtcNow,
        };
        db.MailMessages.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    });

    private Task<string[]> AddressesAsync(long mailbox)
        => ReadAsync(db => db.MailboxAliases.IgnoreQueryFilters().Where(a => a.MailboxId == mailbox).OrderBy(a => a.Address).Select(a => a.Address).ToArrayAsync());

    private Task<string[]> SubjectsAsync(long mailbox)
        => ReadAsync(db => db.MailMessages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox).OrderBy(m => m.Subject).Select(m => m.Subject).ToArrayAsync());

    [DbFact]
    public async Task Assigning_says_which_address_the_mailbox_cannot_have_and_leaves_the_mail_of_somebody_else()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        User jana = await PersonAsync(company.Id, $"jana@{company.Domain}", "Jana");
        long first = await LostAsync(company.Id, "One", $"{jana.Email}, sales@{company.Domain}");
        await LostAsync(company.Id, "Two", jana.Email!);
        await LostAsync(company.Id, "Three", $"sales@{company.Domain}");

        Assert.Equal("/Admin/Unassigned", Target(await AssignAsync(first)));
        string html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains($"Assigned to “Info”: 2. Jana signs in with {jana.Email}. Enter another e-mail there first.", Warning(html));
        Assert.Equal([$"info@{company.Domain}", $"sales@{company.Domain}"], await AddressesAsync(info));
        Assert.Equal(["One", "Three"], await SubjectsAsync(info));   // what is only for Jana waits for her

        // somebody of another company who has an address of ours: that it cannot be, not who it is
        User sven = await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven Secret");
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == sven.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, $"sven@{company.Domain}").SetProperty(u => u.EmailConfirmedDate, DateTime.UtcNow)));
        await AssignAsync(await LostAsync(company.Id, "Four", $"sven@{company.Domain}"));
        html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains($"Assigned to “Info”: 1. sven@{company.Domain}: {AccountNames.AddressSignsIn}", Warning(html));
        Assert.DoesNotContain("Secret", html);

        async Task<HttpResponseMessage> AssignAsync(long id)
            => await (await FormAsync(company.Browser, $"/Admin/Unassigned/Assign?id={id}")).With("Input.MailboxId", info).SendAsync(company.Browser);
    }

    [DbFact]
    public async Task Assigning_to_the_mailbox_that_has_the_address_already_is_nothing_to_speak_of()
    {
        Company company = await CompanyAsync();
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        long first = await LostAsync(company.Id, "One", $"info@{company.Domain}");
        await LostAsync(company.Id, "Two", $"info@{company.Domain}");
        await LostAsync(company.Id, "Thrown away", $"info@{company.Domain}", FolderKind.Trash);

        await (await FormAsync(company.Browser, $"/Admin/Unassigned/Assign?id={first}")).With("Input.MailboxId", info).SendAsync(company.Browser);
        string html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains("data-toast=\"Assigned to “Info”: 2\"", WebUtility.HtmlDecode(html));
        Assert.Equal(["One", "Two"], await SubjectsAsync(info));
        Assert.Equal([$"info@{company.Domain}"], await AddressesAsync(info));
    }

    private static string Warning(string html) => WebUtility.HtmlDecode(Regex.Match(html, "mat-alert--warning.*?</div>", RegexOptions.Singleline).Value);
}
