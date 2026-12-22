using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Pages.Admin.Mailboxes;

public class AccessModel(MatMailDbContext db, MailboxAccessService access) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    public string MailboxName { get; private set; } = string.Empty;
    public bool IsShared { get; private set; }

    /// <summary>The people somebody gave an access, guests too. The owner is not among them: that is said above the list.</summary>
    public IReadOnlyList<MailboxPerson> People { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        Mailbox? mailbox = await db.Mailboxes.AsNoTracking().FirstOrDefaultAsync(m => m.Id == Id && m.Type != MailboxType.Unassigned);
        if (mailbox is null)
        {
            return NotFound();
        }

        MailboxName = mailbox.Name;
        IsShared = mailbox.Type == MailboxType.Shared;
        People = (await access.ListPeopleAsync(Id, HttpContext.RequestAborted)).Where(p => p.Reason == AccessReason.Given).ToList();
        return Page();
    }
}
