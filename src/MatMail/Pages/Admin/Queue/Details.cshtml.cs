using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Queue;

public class DetailsModel(MatMailDbContext db, OutboundQueue queue, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    public OutboundMessage? Item { get; private set; }
    public string? AccountName { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Item = await db.OutboundMessages.AsNoTracking().Select(o => new OutboundMessage
        {
            Id = o.Id, TenantId = o.TenantId, EnvelopeFrom = o.EnvelopeFrom, Recipients = o.Recipients, Subject = o.Subject, SizeBytes = o.SizeBytes, Status = o.Status,
            AttemptCount = o.AttemptCount, NextAttemptDate = o.NextAttemptDate, SentDate = o.SentDate, LastError = o.LastError, CreateDate = o.CreateDate, MailAccountId = o.MailAccountId,
        }).FirstOrDefaultAsync(o => o.Id == Id);
        if (Item is null)
        {
            return this.Gone(l);
        }

        AccountName = Item.MailAccountId is long accountId ? await db.MailAccounts.AsNoTracking().Where(a => a.Id == accountId).Select(a => a.Name).FirstOrDefaultAsync() : null;
        return Page();
    }

    public async Task<IActionResult> OnGetDownloadAsync()
    {
        byte[]? raw = await db.OutboundMessages.AsNoTracking().Where(o => o.Id == Id).Select(o => o.Raw).FirstOrDefaultAsync();
        return raw is null ? this.Gone(l) : File(raw, "message/rfc822", $"queued-{Id}.eml");
    }

    public async Task<IActionResult> OnPostRetryAsync(long id)
    {
        bool done = await queue.RetryNowAsync(id);
        this.Notify(done, l[done ? "The message is tried again now." : "The message cannot be tried again."].Value);
        return RedirectToPage(new { Id = id });
    }

    public async Task<IActionResult> OnPostCancelAsync(long id)
    {
        bool done = await queue.CancelAsync(id);
        this.Notify(done, l[done ? "Sending was cancelled." : "The message cannot be cancelled."].Value);
        return RedirectToPage(new { Id = id });
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        if (await db.OutboundMessages.Where(o => o.Id == id && o.Status != OutboundStatus.Sending).ExecuteDeleteAsync() == 0)
        {
            return this.Gone(l);
        }

        this.Notify(l["The message was deleted."].Value);
        return RedirectToPage("Index");
    }
}
