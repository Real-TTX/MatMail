using MatMail.Data;
using MatMail.Services;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MatMail.Messaging;

/// <summary>
/// Reads the names of the attachments out of the messages from before they were kept (also those of an older backup), once after the start and one message at a time.
/// A message that nobody here has the bytes of (live access) gets an empty list.
/// </summary>
public sealed class AttachmentNamesService(IServiceScopeFactory scopes, ILogger<AttachmentNamesService> logger) : BackgroundService
{
    private const int Batch = 200;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first requests after a start matter more.
        for (TimeSpan pause = TimeSpan.FromSeconds(20); ; pause = TimeSpan.FromMinutes(10))
        {
            await Task.Delay(pause, stoppingToken).ConfigureAwait(false);
            try
            {
                int read = await RunOnceAsync(stoppingToken);
                if (read > 0)
                {
                    logger.LogInformation("The names of the attachments of {Count} older messages were read.", read);
                }

                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Reading the names of older attachments failed; it goes on in ten minutes.");
            }
        }
    }

    /// <returns>How many messages were read.</returns>
    public async Task<int> RunOnceAsync(CancellationToken cancel = default)
    {
        int count = 0;
        while (true)
        {
            using IServiceScope scope = scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            List<long> ids = await db.MailMessages.Where(m => m.HasAttachments && m.AttachmentNames == null).OrderByDescending(m => m.Id).Select(m => m.Id).Take(Batch).ToListAsync(cancel);
            if (ids.Count == 0)
            {
                return count;
            }

            foreach (long id in ids)
            {
                byte[]? raw = await db.MailMessageContents.Where(c => c.MessageId == id).Select(c => c.Raw).FirstOrDefaultAsync(cancel);
                string names = Names(raw);
                await db.MailMessages.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.AttachmentNames, names), cancel);
                count++;
            }
        }
    }

    private static string Names(byte[]? raw)
    {
        if (raw is null)
        {
            return string.Empty;
        }

        try
        {
            using var stream = new MemoryStream(raw, writable: false);
            using MimeMessage message = MimeMessage.Load(stream);
            return MessageParser.AttachmentNames(message) ?? string.Empty;
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }
}
