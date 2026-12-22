using MatMail.Configuration;
using MatMail.Data;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>One thing to do next: a sentence and the button that leads to where it is done.</summary>
/// <param name="Text">A key; <c>{0}</c> in it is <paramref name="Value"/>.</param>
/// <param name="IsProblem">Something is broken, and not only unfinished.</param>
public sealed record DashboardStep(string Text, object? Value, string Button, string Href, bool IsProblem = false);

/// <summary>A number of the tenant and the list behind it.</summary>
/// <param name="Label">A key.</param>
public sealed record DashboardNumber(string Label, long Value, string Href);

/// <param name="Recent">The latest events; null: this person may not read them.</param>
public sealed record DashboardView(IReadOnlyList<DashboardStep> Steps, IReadOnlyList<DashboardNumber> Numbers, IReadOnlyList<ActivityLog>? Recent);

/// <summary>
/// The start page of the administration of the open tenant: what to do next, the numbers, the latest events. Everything only for whoever may do or
/// see it: a step somebody cannot take is no help.
/// </summary>
public sealed class DashboardService(MatMailDbContext db, CurrentUser current, PeopleService people, AppConfig config)
{
    public const int MaxSteps = 5;
    private const int RecentEvents = 8;

    /// <summary>A tenant with one person asks for more people only while it is new: later it is meant to be that way.</summary>
    private static readonly TimeSpan IsNew = TimeSpan.FromDays(30);

    public async Task<DashboardView> GetAsync(CancellationToken cancel = default)
    {
        long here = current.TenantId ?? 0;
        int domains = await CountAsync(Permissions.DomainsManage, db.Domains, cancel);
        int accounts = await CountAsync(Permissions.AccountsManage, db.MailAccounts, cancel);
        int persons = await CountAsync(Permissions.UsersManage, People(here), cancel);

        var steps = new List<DashboardStep>();
        steps.AddRange(await ProblemsAsync(cancel));
        steps.AddRange(await UnassignedAsync(cancel));
        steps.AddRange(BeginningOfMail(domains, accounts));
        steps.AddRange(await PeopleAsync(here, persons, cancel));
        return new DashboardView(steps.Take(MaxSteps).ToList(), await NumbersAsync(persons, domains, accounts, cancel), await RecentAsync(here, cancel));
    }

    /// <summary>Everybody who works here, the guests too.</summary>
    private IQueryable<User> People(long here)
        => db.Users.IgnoreQueryFilters().Where(u => u.TenantId == here || db.TenantMemberships.Any(m => m.TenantId == here && m.UserId == u.Id));

    private async Task<int> CountAsync<T>(string permission, IQueryable<T> rows, CancellationToken cancel)
        => current.Can(permission) ? await rows.CountAsync(cancel) : 0;

    /// <summary>Accounts mail is not fetched from, and directories that could not be asked: their people cannot sign in until it works again.</summary>
    private async Task<List<DashboardStep>> ProblemsAsync(CancellationToken cancel)
    {
        var failing = new List<(string Name, string Href)>();
        if (current.Can(Permissions.AccountsManage))
        {
            var accounts = await db.MailAccounts.AsNoTracking()
                .Where(a => a.IsEnabled && a.LastSyncState == SyncState.Error)
                .OrderBy(a => a.Name).Take(MaxSteps).Select(a => new { a.Id, a.Name }).ToListAsync(cancel);
            failing.AddRange(accounts.Select(a => (a.Name, $"/Admin/Accounts/Edit?id={a.Id}")));
        }

        if (current.Can(Permissions.DirectoriesManage))
        {
            var directories = await db.DirectoryConnections.AsNoTracking()
                .Where(d => d.IsActive && (d.LastSyncOk == false || (d.LastSyncDate == null && d.LastCheckOk == false)))   // once compared, the comparison tells
                .OrderBy(d => d.Name).Take(MaxSteps).Select(d => new { d.Id, d.Name }).ToListAsync(cancel);
            failing.AddRange(directories.Select(d => (d.Name, $"/Admin/Directories/Edit?id={d.Id}")));
        }

        return failing.ConvertAll(f => new DashboardStep(Texts.TextKey("{0} reports an error."), f.Name, Texts.TextKey("Check"), f.Href, IsProblem: true));
    }

    private async Task<List<DashboardStep>> UnassignedAsync(CancellationToken cancel)
    {
        if (!current.Can(Permissions.UnassignedManage))
        {
            return [];
        }

        int waiting = await db.MailMessages.CountAsync(m => db.Mailboxes.Any(b => b.Id == m.MailboxId && b.Type == MailboxType.Unassigned), cancel);
        return waiting == 0 ? [] : [new DashboardStep(Texts.TextKey("Unassigned messages: {0}"), waiting, Texts.TextKey("Assign"), "/Admin/Unassigned")];
    }

    /// <summary>What has to be there before the first message arrives.</summary>
    private IEnumerable<DashboardStep> BeginningOfMail(int domains, int accounts)
    {
        if (domains == 0 && current.Can(Permissions.DomainsManage))
        {
            yield return new DashboardStep("Add your domain.", null, Texts.TextKey("Add domain"), "/Admin/Domains/Edit");
        }

        // A server that delivers directly usually gets its mail directly as well.
        if (accounts == 0 && !config.Queue.AllowDirectDelivery && current.Can(Permissions.AccountsManage))
        {
            yield return new DashboardStep("Add the account MatMail fetches your mail from.", null, Texts.TextKey("Add account"), "/Admin/Accounts/Edit");
        }
    }

    private async Task<List<DashboardStep>> PeopleAsync(long here, int persons, CancellationToken cancel)
    {
        var steps = new List<DashboardStep>();
        if (!current.Can(Permissions.UsersManage))
        {
            return steps;
        }

        DateTime newSince = DateTime.UtcNow - IsNew;
        if (persons == 1 && await db.Tenants.AnyAsync(t => t.Id == here && t.CreateDate > newSince, cancel))
        {
            steps.Add(new DashboardStep("Add more people.", null, Texts.TextKey("Add person"), "/Admin/Users/New"));
        }

        (_, int withoutMailbox) = await people.ListAsync(new PeopleQuery(Show: "nomailbox", PageSize: 1), cancel);   // the list the button opens
        if (withoutMailbox > 0)
        {
            steps.Add(new DashboardStep(Texts.TextKey("People without a mailbox: {0}"), withoutMailbox, Texts.TextKey("Show"), "/Admin/Users?show=nomailbox"));
        }

        // Only those at home here: the address of a guest is given by the tenant they come from.
        int withoutEmail = await db.Users.CountAsync(u => u.TenantId == here && u.Email == null && u.IsActive && u.DirectoryDisabledDate == null, cancel);
        if (withoutEmail > 0)
        {
            steps.Add(new DashboardStep(Texts.TextKey("People without an e-mail address: {0}"), withoutEmail, Texts.TextKey("Show"), "/Admin/Users?show=noemail"));
        }

        return steps;
    }

    private async Task<List<DashboardNumber>> NumbersAsync(int persons, int domains, int accounts, CancellationToken cancel)
    {
        var numbers = new List<DashboardNumber>();
        void Add(string permission, string label, long value, string href)
        {
            if (current.Can(permission))
            {
                numbers.Add(new DashboardNumber(label, value, href));
            }
        }

        Add(Permissions.UsersManage, Texts.TextKey("People"), persons, "/Admin/Users");
        Add(Permissions.MailboxesManage, Texts.TextKey("Mailboxes"),
            await CountAsync(Permissions.MailboxesManage, db.Mailboxes.Where(m => m.Type != MailboxType.Unassigned), cancel), "/Admin/Mailboxes");
        Add(Permissions.DomainsManage, Texts.TextKey("Domains"), domains, "/Admin/Domains");
        Add(Permissions.AccountsManage, Texts.TextKey("External accounts"), accounts, "/Admin/Accounts");
        Add(Permissions.QueueManage, Texts.TextKey("Waiting to be sent"),
            await CountAsync(Permissions.QueueManage, db.OutboundMessages.Where(o => o.Status == OutboundStatus.Pending || o.Status == OutboundStatus.Sending), cancel), "/Admin/Queue");
        return numbers;
    }

    /// <summary>
    /// The events of this tenant (those of the installation are the platform's), without the plain sign-ins and changes of the tenant: they would be all
    /// there is to see.
    /// </summary>
    private async Task<IReadOnlyList<ActivityLog>?> RecentAsync(long here, CancellationToken cancel)
        => !current.Can(Permissions.LogsView)
            ? null
            : await db.ActivityLogs.AsNoTracking()
                .Where(l => l.TenantId == here && !(l.Category == ActivityCategory.Auth && l.Level == ActivityLevel.Info
                    && (EF.Functions.Like(l.Message, "'%' signed in%") || EF.Functions.Like(l.Message, "'%' switched to the tenant %"))))
                .OrderByDescending(l => l.CreateDate).ThenByDescending(l => l.Id).Take(RecentEvents).ToListAsync(cancel);
}
