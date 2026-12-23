using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>The mailboxes of the company, each with the people who can open it.</summary>
public class IndexModel(MailboxService mailboxes, MailboxAccessService access) : PageModel
{
    /// <summary>So many names stand in a row; the others are a number.</summary>
    private const int NamesShown = 2;

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Type { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    public PageResult<MailboxRow> Paged { get; private set; } = new([], 0, 1, 1, Pager.DefaultPageSize);

    /// <summary>Who can open the mailboxes of this page, guests too.</summary>
    private Dictionary<long, IReadOnlyList<MailboxPerson>> People { get; set; } = [];

    /// <summary>"Jana Beispiel, Lena Sommer, +2"; empty: nobody. Without those who cannot sign in: they stand on the page of the mailbox.</summary>
    public string NamesOf(long mailboxId)
    {
        List<MailboxPerson> people = (People.GetValueOrDefault(mailboxId) ?? []).Where(p => !p.IsOff).ToList();
        int shown = people.Count == NamesShown + 1 ? people.Count : NamesShown;   // "+1" would take as much room as the name
        IEnumerable<string> names = people.Take(shown).Select(p => p.Name);
        return string.Join(", ", people.Count > shown ? names.Append($"+{people.Count - shown}") : names);
    }

    public async Task OnGetAsync()
    {
        IReadOnlyList<long> found = string.IsNullOrWhiteSpace(Search) ? [] : await access.FindPeopleAsync(Pager.ContainsPattern(Search), HttpContext.RequestAborted);
        MailboxType? type = Enum.TryParse(Type, out MailboxType wanted) && Enum.IsDefined(wanted) ? wanted : null;
        Paged = await mailboxes.ListAsync(new MailboxQuery(Search, found, type, Status, Sort, PageNumber));
        PageNumber = Paged.PageNumber;
        People = await access.ListPeopleAsync(Paged.Rows.Select(m => m.Id).ToArray(), HttpContext.RequestAborted);
    }
}
