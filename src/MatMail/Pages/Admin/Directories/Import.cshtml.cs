using MatMail.Data;
using MatMail.Directories;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Directories;

/// <summary>Chooses people of a directory and makes users of them, so that they exist (and can be given a mailbox and rights) before they sign in the first time.</summary>
public class ImportModel(MatMailDbContext db, DirectoryService directories, DirectoryProvisioner provisioner, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>How many people one page shows (a directory can have many thousands: the search narrows it down).</summary>
    public const int Limit = 200;

    /// <summary>The most people one import takes.</summary>
    public const int MaxImport = 500;

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    public DirectoryConnection? Connection { get; private set; }
    public IReadOnlyList<PersonRow> People { get; private set; } = Array.Empty<PersonRow>();
    public IReadOnlyList<SelectListItem> RoleItems { get; private set; } = Array.Empty<SelectListItem>();

    /// <summary>What people get when no role is chosen, by its name.</summary>
    public string RoleOfEverybody { get; private set; } = string.Empty;
    public bool Truncated { get; private set; }

    /// <summary>Why the directory gives no list at all: there is nobody to search for or to choose then.</summary>
    public string? Problem { get; private set; }

    [BindProperty]
    public ImportInput Input { get; set; } = new();

    public enum PersonState
    {
        /// <summary>Nobody here has the login or the address yet.</summary>
        New,

        /// <summary>A user was made from this person (or they signed in already).</summary>
        Imported,

        /// <summary>A user with this login name exists that has a password of its own.</summary>
        Local,

        /// <summary>A user with a password of its own has the address of this person.</summary>
        SameAddress,

        /// <summary>The login name belongs to a user of another directory or tenant.</summary>
        Taken,
    }

    /// <param name="Here">The name of the local user the person would be switched to.</param>
    public sealed record PersonRow(DirectoryUser Person, PersonState State, string? Here = null)
    {
        /// <summary>That name when it is another one than in the directory: then it is worth a look.</summary>
        public string? OtherName => Here == Person.DisplayName ? null : Here;
    }

    public class ImportInput
    {
        public string[] Selected { get; set; } = Array.Empty<string>();
        public long[] RoleIds { get; set; } = Array.Empty<long>();
        public bool CreateMailbox { get; set; } = true;
        public bool SwitchExisting { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        Input.RoleIds = Connection!.DefaultRoleIds;
        Input.CreateMailbox = Connection.CreateMailbox;
        await SearchAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string[] logins = (Input.Selected ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxImport).ToArray();
        if (logins.Length == 0)
        {
            this.Notify(l["Nobody was chosen."].Value, NoticeKind.Warn);
            return RedirectToPage(new { Id, Search });
        }

        DirectoryConnection dir = Connection!;
        long[] roles = (Input.RoleIds ?? Array.Empty<long>()).Distinct().ToArray();
        if (!await provisioner.MayHandOutAsync(roles, dir, HttpContext.RequestAborted))
        {
            this.Notify(l["You cannot hand out a role with permissions you do not hold yourself."].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id, Search });
        }

        var problems = new List<string>();
        var people = new List<DirectoryUser>();
        try
        {
            // Everybody is asked for before anybody is written: a directory that stops answering leaves no import behind that is half done.
            foreach (string login in logins)
            {
                DirectoryLookup found = await directories.FindUserAsync(dir, login, HttpContext.RequestAborted);
                if (found.User is { } person)
                {
                    people.Add(person);
                }
                else
                {
                    problems.Add(string.Format(l["“{0}” is not in the directory (any more) or not in the group that may sign in."].Value, login));
                }
            }
        }
        catch (DirectoryException ex)
        {
            this.Notify(LogTexts.ShowAll(ex.Message, l), NoticeKind.Danger);
            return RedirectToPage(new { Id, Search });
        }

        IReadOnlyDictionary<string, KnownPerson> here = await provisioner.FindHereAsync(dir, people, HttpContext.RequestAborted);

        // People may write the address of somebody else into their own entry: several who say they are the same user are never switched together.
        HashSet<long> claimed = here.Values.Where(k => k.DirectoryId is null).GroupBy(k => k.UserId).Where(same => same.Count() > 1).Select(same => same.Key).ToHashSet();
        int created = 0, switched = 0, skipped = problems.Count;
        foreach (DirectoryUser person in people)
        {
            KnownPerson? known = here.GetValueOrDefault(person.Dn);
            if (known is null)
            {
                (User? user, string? error, string? mailbox) = await provisioner.CreateUserAsync(dir, person, roles, Input.CreateMailbox, HttpContext.RequestAborted);
                if (user is null)
                {
                    skipped++;
                    problems.Add($"{person.Login}: {l[error!]}");
                    continue;
                }

                created++;
                if (mailbox is not null)
                {
                    problems.Add($"{person.Login}: {l[mailbox]}");
                }
            }
            else if (known.SomebodyElse)
            {
                skipped++;
                problems.Add($"{person.Login}: {l[AccountNames.UsernameTaken]}");
            }
            else if (known.DirectoryId == dir.Id)
            {
                skipped++;   // there already
            }
            else if (known.DirectoryId is not null)
            {
                skipped++;
                problems.Add(string.Format(l["“{0}” signs in through another directory."].Value, person.Login));
            }
            else if (Input.SwitchExisting && claimed.Contains(known.UserId))
            {
                skipped++;
                problems.Add($"{person.Login}: {string.Format(l["Several of the chosen people match “{0}”. Choose one of them."].Value, known.Name)}");
            }
            else if (Input.SwitchExisting)
            {
                User? user = await db.Users.FirstOrDefaultAsync(u => u.Id == known.UserId);
                string? error = user is null ? UserService.NoSuchPerson : await provisioner.LinkAsync(dir, person, user, HttpContext.RequestAborted);
                if (error is not null)
                {
                    skipped++;
                    problems.Add($"{person.Login}: {l[error]}");
                    continue;
                }

                switched++;
            }
            else if (known.ByAddress)
            {
                skipped++;
                problems.Add($"{person.Login}: {l[DirectoryProvisioner.HereAlready]}");
            }
            else
            {
                skipped++;
                problems.Add(string.Format(l["“{0}” is here already, with a password of their own."].Value, person.Login));
            }
        }

        string summary = string.Format(l["Added: {0}. Switched to the directory: {1}. Left out: {2}."].Value, created, switched, skipped);
        if (problems.Count > 0)
        {
            summary += " " + string.Join(" ", problems.Take(5)) + (problems.Count > 5 ? " …" : string.Empty);
        }

        this.Notify(summary, created + switched > 0 && skipped == 0 && problems.Count == 0 ? NoticeKind.Ok : NoticeKind.Warn);
        return RedirectToPage(new { Id, Search });
    }

    // ---------------------------------------------------------------------------------------------------------------

    private async Task<bool> LoadAsync()
    {
        Connection = await db.DirectoryConnections.AsNoTracking().FirstOrDefaultAsync(d => d.Id == Id);
        if (Connection is null)
        {
            return false;
        }

        RoleItems = (await provisioner.ListRolesAsync(Connection, HttpContext.RequestAborted)).Select(r => new SelectListItem(RoleText.Name(RoleLabel.Of(r), l), r.Id.ToString())).ToList();
        RoleOfEverybody = RoleText.Name(await provisioner.RoleOfEverybodyAsync(HttpContext.RequestAborted), l);
        return true;
    }

    /// <summary>The people the directory has (or the search finds), each with what MatMail knows of them.</summary>
    private async Task SearchAsync()
    {
        try
        {
            IReadOnlyList<DirectoryUser> found = await directories.SearchUsersAsync(Connection!, Search, Limit + 1, HttpContext.RequestAborted);
            Truncated = found.Count > Limit;

            DirectoryUser[] page = found.Take(Limit).ToArray();
            IReadOnlyDictionary<string, KnownPerson> here = await provisioner.FindHereAsync(Connection!, page, HttpContext.RequestAborted);
            People = page.Select(p => here.GetValueOrDefault(p.Dn) is { } known ? new PersonRow(p, StateOf(known), known.DirectoryId is null ? known.Name : null) : new PersonRow(p, PersonState.New)).ToList();
        }
        catch (DirectoryException ex)
        {
            Problem = LogTexts.ShowAll(ex.Message, l);
        }
    }

    private PersonState StateOf(KnownPerson known)
        => known.DirectoryId == Id && !known.SomebodyElse ? PersonState.Imported
            : known.DirectoryId is not null ? PersonState.Taken
            : known.ByAddress ? PersonState.SameAddress
            : PersonState.Local;
}
