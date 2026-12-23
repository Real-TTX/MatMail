using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Signatures;

public class IndexModel(MatMailDbContext db, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Kind { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Scope { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "name_asc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    /// <summary>Something is searched or filtered: an empty list says "nothing matches" and not "nothing yet".</summary>
    public bool IsFiltered => !string.IsNullOrWhiteSpace(Search) || !string.IsNullOrEmpty(Kind) || !string.IsNullOrEmpty(Scope);

    public PageResult<Signature> Paged { get; private set; } = new(Array.Empty<Signature>(), 0, 1, 1, Pager.DefaultPageSize);
    private Dictionary<long, string> _mailboxNames = new();
    private Dictionary<long, string> _userNames = new();

    public async Task OnGetAsync()
    {
        IQueryable<Signature> query = db.Signatures.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(Search))
        {
            string pattern = Pager.ContainsPattern(Search);
            query = query.Where(s => EF.Functions.ILike(s.Name, pattern, "\\") || EF.Functions.ILike(s.Html, pattern, "\\"));
        }

        if (Enum.TryParse(Kind, out SignatureKind kind))
        {
            query = query.Where(s => s.Kind == kind);
        }

        if (Enum.TryParse(Scope, out AppliesTo scope))
        {
            query = query.Where(s => s.Scope == scope);
        }

        query = Sort switch
        {
            "name_desc" => query.OrderByDescending(s => s.Name),
            "created_desc" => query.OrderByDescending(s => s.CreateDate),
            _ => query.OrderBy(s => s.Name),
        };

        Paged = await query.ToPageAsync(PageNumber);
        PageNumber = Paged.PageNumber;
        _mailboxNames = await db.Mailboxes.AsNoTracking().ToDictionaryAsync(m => m.Id, m => m.Name);
        _userNames = await db.NamesOfPeopleAsync();
    }

    public string Target(Signature signature) => SenderChoices.Target(signature.Scope, signature.MailboxId, signature.UserId, _mailboxNames, _userNames, l);
}
