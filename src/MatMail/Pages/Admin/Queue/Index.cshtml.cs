using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Queue;

public class IndexModel(MatMailDbContext db, OutboundQueue queue, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    /// <summary>waiting (the dashboard links here with it) | the name of a state | All; empty: what has not left yet.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Sort { get; set; } = "created_desc";

    [BindProperty(SupportsGet = true)]
    public int PageNumber { get; set; } = 1;

    /// <summary>Something is searched or filtered: an empty list says "nothing matches" and not "everything is sent". That is true of "waiting" as well, unless something failed.</summary>
    public bool IsFiltered => !string.IsNullOrWhiteSpace(Search) || (!string.IsNullOrEmpty(Status) && (Status != "waiting" || AnyFailed));

    /// <summary>There is something to try again.</summary>
    public bool AnyFailed { get; private set; }

    /// <summary>Messages that are done stand in the list: only then it offers to clear them away.</summary>
    public bool ShowsFinished => Paged.Rows.Any(o => o.Status is OutboundStatus.Sent or OutboundStatus.Cancelled);

    public PageResult<QueueRow> Paged { get; private set; } = new(Array.Empty<QueueRow>(), 0, 1, 1, Pager.DefaultPageSize);

    public sealed record QueueRow(
        long Id, string Subject, string EnvelopeFrom, string[] Recipients, long SizeBytes, OutboundStatus Status, int AttemptCount,
        DateTime NextAttemptDate, DateTime CreateDate, string? LastError);

    public async Task OnGetAsync()
    {
        IQueryable<OutboundMessage> query = db.OutboundMessages.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(Search))
        {
            string pattern = Pager.ContainsPattern(Search);
            query = query.Where(o => EF.Functions.ILike(o.Subject, pattern) || EF.Functions.ILike(o.EnvelopeFrom, pattern)
                                     || (o.LastError != null && EF.Functions.ILike(o.LastError, pattern))
                                     || o.Recipients.Any(r => EF.Functions.ILike(r, pattern)));
        }

        if (Status == "waiting")
        {
            query = query.WaitingToBeSent();
        }
        else if (Enum.TryParse(Status, out OutboundStatus status))
        {
            query = query.Where(o => o.Status == status);
        }
        else if (string.IsNullOrEmpty(Status))
        {
            // What the page is about: what has not left yet. The others are one choice of the filter away.
            query = query.Where(o => o.Status != OutboundStatus.Sent && o.Status != OutboundStatus.Cancelled);
        }

        query = Sort switch
        {
            "created_asc" => query.OrderBy(o => o.CreateDate),
            "next_asc" => query.OrderBy(o => o.NextAttemptDate),
            _ => query.OrderByDescending(o => o.CreateDate),
        };

        Paged = await query
            .Select(o => new QueueRow(o.Id, o.Subject, o.EnvelopeFrom, o.Recipients, o.SizeBytes, o.Status, o.AttemptCount, o.NextAttemptDate, o.CreateDate, o.LastError))
            .ToPageAsync(PageNumber);
        PageNumber = Paged.PageNumber;
        AnyFailed = await db.OutboundMessages.AnyAsync(o => o.Status == OutboundStatus.Failed);
    }

    public async Task<IActionResult> OnPostRetryAsync(long id)
    {
        bool done = await queue.RetryNowAsync(id);
        this.Notify(done, l[done ? "The message is tried again now." : "The message cannot be tried again."].Value);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRetryAllFailedAsync()
    {
        long[] ids = await db.OutboundMessages.Where(o => o.Status == OutboundStatus.Failed).Select(o => o.Id).ToArrayAsync();
        foreach (long id in ids)
        {
            await queue.RetryNowAsync(id);
        }

        this.Notify(ids.Length == 1 ? l["The message is tried again now."].Value : string.Format(l["{0} messages are tried again now."].Value, ids.Length));
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostClearFinishedAsync()
    {
        int removed = await db.OutboundMessages.Where(o => o.Status == OutboundStatus.Sent || o.Status == OutboundStatus.Cancelled).ExecuteDeleteAsync();
        this.Notify(removed == 1 ? l["The message was removed from the list."].Value : string.Format(l["{0} messages were removed from the list."].Value, removed));
        return RedirectToPage();
    }
}
