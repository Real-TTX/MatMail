using System.Data;
using System.Globalization;
using System.Linq.Expressions;
using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Messaging;

/// <summary>A message as an app keeps it. <see cref="IsDeleted"/>: marked by a mail program, not removed yet.</summary>
public sealed record SyncMessage(
    long Id, long MailboxId, long FolderId, string? MessageId, string? ThreadKey, string Subject, string FromName, string FromAddress, string ToSummary, string Preview,
    DateTime ReceivedDate, DateTime? SentDate, long SizeBytes, bool IsRead, bool IsStarred, bool IsAnswered, bool IsForwarded, bool IsDraft, bool IsDeleted, bool HasAttachments, string[] Keywords, string[] AttachmentNames);

/// <summary>Where a folder stands: nothing happened in it while <see cref="Cursor"/> and <see cref="Total"/> are the ones an app knows.</summary>
public sealed record SyncFolderState(long Id, long MailboxId, string Cursor, int Total, int Unread);

/// <summary>What changed in a folder. <see cref="Reset"/>: the cursor is worth nothing any more, the folder has to be loaded anew.</summary>
public sealed record SyncChanges(bool Reset, IReadOnlyList<SyncMessage> Messages, string Cursor, bool More, int Total);

/// <summary>A piece of a folder, the newest first; <see cref="Next"/> asks for the one after it, null at the end.</summary>
public sealed record SyncPage(IReadOnlyList<SyncMessage> Messages, string? Next);

/// <summary>
/// Keeps a copy of a folder in an app up to date (docs/APP-API.md). Every change of a message gives it the next number of its folder (<see cref="MailFolder.ModSeq"/>),
/// so "what changed since" is a query. What was removed or moved away leaves no trace: the app counts, and when its number is not <see cref="SyncChanges.Total"/>
/// it asks for the ids. Whether the user may see the folder is the caller's business (<see cref="MailAccessService"/>).
/// </summary>
public sealed class MailChangeService(MatMailDbContext db, MailStore store)
{
    public const int DefaultSize = 200;
    public const int MaxSize = 500;

    private static readonly Expression<Func<MailMessage, SyncMessage>> Describe = m => new SyncMessage(
        m.Id, m.MailboxId, m.FolderId, m.MessageIdHeader, m.ThreadKey, m.Subject, m.FromName, m.FromAddress, m.ToSummary, m.Preview,
        m.ReceivedDate, m.SentDate, m.SizeBytes, m.IsRead, m.IsStarred, m.IsAnswered, m.IsForwarded, m.IsDraft, m.IsDeleted, m.HasAttachments, m.Keywords, Lines(m.AttachmentNames));

    private static string[] Lines(string? text) => string.IsNullOrEmpty(text) ? [] : text.Split('\n');

    /// <summary>Whether the names of the attachments are known for every message, also for those from before they were kept.</summary>
    public async Task<bool> HasAttachmentNamesAsync(IEnumerable<long> mailboxIds, CancellationToken cancel = default)
    {
        long[] ids = mailboxIds.ToArray();
        return !await db.MailMessages.AnyAsync(m => ids.Contains(m.MailboxId) && m.HasAttachments && m.AttachmentNames == null, cancel);
    }

    /// <summary>All folders of these mailboxes.</summary>
    public async Task<IReadOnlyList<SyncFolderState>> StateAsync(IEnumerable<long> mailboxIds, CancellationToken cancel = default)
    {
        long[] ids = mailboxIds.ToArray();
        await using IDbContextTransaction moment = await OneMomentAsync(cancel);
        var folders = await db.MailFolders.AsNoTracking().Where(f => ids.Contains(f.MailboxId)).OrderBy(f => f.Id)
            .Select(f => new { f.Id, f.MailboxId, f.UidValidity, f.ModSeq }).ToListAsync(cancel);
        Dictionary<long, (int Total, int Unread)> counts = await store.GetCountsAsync(folders.Select(f => f.Id), cancel);
        return folders.Select(f => new SyncFolderState(f.Id, f.MailboxId, new Cursor(f.UidValidity, f.ModSeq).ToString(), counts[f.Id].Total, counts[f.Id].Unread)).ToList();
    }

    /// <summary>What changed since a cursor, the oldest change first. Without one: only where the folder stands now, before it is loaded for the first time.</summary>
    /// <param name="from">Only messages that arrived at this time or later, for an app that keeps the last weeks; <see cref="SyncChanges.Total"/> counts them alone.</param>
    public async Task<SyncChanges> ChangesAsync(long folderId, string? since, DateTime? from, int? size, CancellationToken cancel = default)
    {
        await using IDbContextTransaction moment = await OneMomentAsync(cancel);
        var folder = await db.MailFolders.AsNoTracking().Where(f => f.Id == folderId).Select(f => new { f.UidValidity, f.ModSeq }).FirstAsync(cancel);
        var now = new Cursor(folder.UidValidity, folder.ModSeq);
        IQueryable<MailMessage> kept = Kept(folderId, from);
        int total = await kept.CountAsync(cancel);
        if (string.IsNullOrEmpty(since))
        {
            return new SyncChanges(false, [], now.ToString(), false, total);
        }

        // Another validity: the folder comes from a backup. A number the folder has not reached yet: likewise.
        if (Cursor.Parse(since) is not { } last || last.Validity != now.Validity || last.ModSeq > now.ModSeq)
        {
            return new SyncChanges(true, [], now.ToString(), false, total);
        }

        int take = Math.Clamp(size ?? DefaultSize, 1, MaxSize);
        var rows = await kept
            .Where(m => m.ModSeq > last.ModSeq || (m.ModSeq == last.ModSeq && m.Id > last.Id))   // one action changes many messages under one number
            .OrderBy(m => m.ModSeq).ThenBy(m => m.Id)
            .Select(m => new { m.ModSeq, m.Id })
            .Take(take + 1).ToListAsync(cancel);
        bool more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(take);
        }

        long[] ids = rows.Select(r => r.Id).ToArray();
        Dictionary<long, SyncMessage> messages = await db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.Id)).Select(Describe).ToDictionaryAsync(m => m.Id, cancel);
        Cursor next = more ? new Cursor(now.Validity, rows[^1].ModSeq, rows[^1].Id) : now;
        return new SyncChanges(false, ids.Select(id => messages[id]).ToList(), next.ToString(), more, total);
    }

    /// <summary>The messages of a folder for the first time, the newest first.</summary>
    /// <param name="before"><see cref="SyncPage.Next"/> of the piece before; mail that arrives in between moves nothing.</param>
    public async Task<SyncPage> LoadAsync(long folderId, string? before, DateTime? from, int? size, CancellationToken cancel = default)
    {
        IQueryable<MailMessage> kept = Kept(folderId, from);
        if (!string.IsNullOrEmpty(before))
        {
            if (Numbers(before, 2) is not [long ticks, long id] || ticks > DateTime.MaxValue.Ticks)
            {
                return new SyncPage([], null);
            }

            var date = new DateTime(ticks, DateTimeKind.Utc);
            kept = kept.Where(m => m.ReceivedDate < date || (m.ReceivedDate == date && m.Id < id));
        }

        int take = Math.Clamp(size ?? DefaultSize, 1, MaxSize);
        List<SyncMessage> messages = await kept.OrderByDescending(m => m.ReceivedDate).ThenByDescending(m => m.Id).Take(take + 1).Select(Describe).ToListAsync(cancel);
        if (messages.Count <= take)
        {
            return new SyncPage(messages, null);
        }

        messages.RemoveAt(take);
        return new SyncPage(messages, string.Create(CultureInfo.InvariantCulture, $"{messages[^1].ReceivedDate.Ticks}.{messages[^1].Id}"));
    }

    /// <summary>Every message that is in the folder, to find what is gone.</summary>
    public async Task<long[]> IdsAsync(long folderId, DateTime? from, CancellationToken cancel = default)
        => await Kept(folderId, from).OrderBy(m => m.Id).Select(m => m.Id).ToArrayAsync(cancel);

    private IQueryable<MailMessage> Kept(long folderId, DateTime? from)
    {
        IQueryable<MailMessage> all = db.MailMessages.AsNoTracking().Where(m => m.FolderId == folderId);
        return from is { } date ? all.Where(m => m.ReceivedDate >= date) : all;
    }

    /// <summary>The number of the folder, the messages and their count as they were at one moment: a change in between would be skipped for good.</summary>
    private Task<IDbContextTransaction> OneMomentAsync(CancellationToken cancel) => db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancel);

    private static long[]? Numbers(string text, int count)
    {
        string[] parts = text.Split('.');
        var numbers = new long[count];
        for (int i = 0; i < count; i++)
        {
            if (parts.Length != count || !long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return numbers;
    }

    /// <summary>A place in the changes of a folder. Everything of <see cref="ModSeq"/> up to the message <see cref="Id"/> is known.</summary>
    private sealed record Cursor(long Validity, long ModSeq, long Id = long.MaxValue)
    {
        public static Cursor? Parse(string text) => Numbers(text, 3) is [long validity, long modSeq, long id] ? new Cursor(validity, modSeq, id) : null;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Validity}.{ModSeq}.{Id}");
    }
}
