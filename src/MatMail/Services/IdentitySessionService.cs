using System.Collections.Concurrent;
using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>
/// The back-channel logout of MatIdentity (MatPlatform 1.4.0, <c>POST /signout-backchannel</c>): MatIdentity says that a person signed out there,
/// or that an administrator ended their sessions, and MatMail ends its own sessions of that person. A session is a row of <c>UserSession</c>, so
/// ending it is deleting the row and dropping it from <see cref="SessionCache"/>: the next request of its cookie finds no session and is signed out
/// (<see cref="SessionCookieEvents"/>). What is still on its way to a session – the ticket of the code page, a pending link – is held by
/// <see cref="EndedIdentitySessions"/>.
/// </summary>
public sealed class IdentitySessionService(MatMailDbContext db, SessionCache cache, EndedIdentitySessions ended, ActivityLogger log, AppDeviceRevocation devices)
{
    public const int MaxSessionIdLength = 200;

    /// <summary>
    /// <paramref name="sessionId"/> set: the sessions that started with that session of MatIdentity (and, when <paramref name="subject"/> is set too,
    /// belong to the user linked to it). Only <paramref name="subject"/>: every session of the user linked to it, whatever way it was signed in.
    /// It is remembered first and looked up then: also for somebody nobody here knows yet, who may be choosing an invitation at this moment. Then the
    /// session alone decides: it may have been left open when the account was disconnected. Returns how many sessions ended.
    /// </summary>
    public async Task<int> EndSessionsAsync(string? subject, string? sessionId, CancellationToken cancel = default)
    {
        subject = string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();
        sessionId = string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > MaxSessionIdLength ? null : sessionId;
        if (subject is null && sessionId is null)
        {
            return 0;
        }

        if (sessionId is not null)
        {
            ended.EndSession(sessionId);
        }
        else
        {
            ended.EndSubject(subject!);
        }

        long? userId = subject is null ? null
            : await db.Users.IgnoreQueryFilters().Where(u => u.ExternalSubject == subject).Select(u => (long?)u.Id).FirstOrDefaultAsync(cancel);
        if (sessionId is null && userId is null)
        {
            return 0;   // nobody here is linked to this person, and nothing says which sessions were theirs
        }

        if (sessionId is null)
        {
            ended.EndUser(userId!.Value);
        }

        IQueryable<UserSession> sessions = db.UserSessions
            .Where(s => (sessionId == null || s.IdentitySessionId == sessionId) && (userId == null || s.UserId == userId));
        var gone = await sessions.Select(s => new { s.Token, s.UserId }).ToListAsync(cancel);
        if (gone.Count > 0)
        {
            List<Guid> tokens = gone.Select(s => s.Token).ToList();
            await db.UserSessions.Where(s => tokens.Contains(s.Token)).ExecuteDeleteAsync(cancel);
            foreach (Guid token in tokens)
            {
                cache.Invalidate(token);
            }
        }

        if (sessionId is null)
        {
            await devices.EndAllAsync(userId!.Value, cancel);   // signed out everywhere: the apps as well
        }

        foreach (long user in gone.Select(s => s.UserId).Append(userId ?? 0).Where(id => id != 0).Distinct())
        {
            var who = await db.Users.IgnoreQueryFilters().Where(u => u.Id == user).Select(u => new { AccountName = u.Email ?? u.Username, u.TenantId }).FirstAsync(cancel);
            int count = gone.Count(s => s.UserId == user);
            string what = sessionId is null ? "signed out everywhere" : "signed out";
            await log.InfoAsync(ActivityCategory.Auth, $"MatIdentity: '{who.AccountName}' {what}; {count} session(s) here ended.", tenantId: who.TenantId, userId: user);
        }

        return gone.Count;
    }

    /// <summary>
    /// Whether a sign-in that is still on its way (the ticket of the code page, a pending link) came from a session of MatIdentity that has ended
    /// since: its <paramref name="sessionId"/> was ended, or every session of <paramref name="userId"/> was ended after <paramref name="sinceUtc"/>.
    /// </summary>
    public bool HasEnded(string? sessionId, long userId, DateTime? sinceUtc) => ended.HasEnded(sessionId, userId, sinceUtc);

    /// <summary>The same for a person who is nobody here yet: <paramref name="sessionId"/> was ended, or everything of <paramref name="subject"/> while a pending link lives.</summary>
    public bool HasEnded(string? sessionId, string subject) => ended.HasEnded(sessionId, subject);
}

/// <summary>
/// The sessions of MatIdentity that ended in the last minutes, in memory (a singleton): what has no <c>UserSession</c> row yet – the ticket of the
/// code page (five minutes), a pending link (ten) – is checked against it before its session is made. Older entries are dropped; a restart forgets
/// them, which only matters for a sign-in that was half done at that moment.
/// </summary>
public sealed class EndedIdentitySessions(TimeProvider time)
{
    public static readonly TimeSpan Remembered = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, DateTime> _users = new();
    private readonly ConcurrentDictionary<string, DateTime> _subjects = new(StringComparer.Ordinal);

    public void EndSession(string sessionId)
    {
        Prune();
        _sessions[sessionId] = Now;
    }

    public void EndUser(long userId)
    {
        Prune();
        _users[userId] = Now;
    }

    /// <summary>Everything of a person of MatIdentity, whether they are somebody here or not.</summary>
    public void EndSubject(string subject)
    {
        Prune();
        _subjects[subject] = Now;
    }

    public bool HasEnded(string? sessionId, long userId, DateTime? sinceUtc)
        => HasSessionEnded(sessionId) || (_users.TryGetValue(userId, out DateTime all) && Now - all < Remembered && (sinceUtc is null || all >= sinceUtc));

    /// <summary>For a pending link, which does not say when it was made: within its life the end of everything counts, also when the link is newer.</summary>
    public bool HasEnded(string? sessionId, string subject)
        => HasSessionEnded(sessionId) || (_subjects.TryGetValue(subject, out DateTime all) && Now - all < MatIdentityPendingLink.Lifetime);

    private bool HasSessionEnded(string? sessionId) => sessionId is not null && _sessions.TryGetValue(sessionId, out DateTime at) && Now - at < Remembered;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private void Prune()
    {
        DateTime limit = Now - Remembered;
        foreach (var entry in _sessions.Where(e => e.Value < limit))
        {
            _sessions.TryRemove(entry.Key, out _);
        }

        foreach (var entry in _users.Where(e => e.Value < limit))
        {
            _users.TryRemove(entry.Key, out _);
        }

        foreach (var entry in _subjects.Where(e => e.Value < limit))
        {
            _subjects.TryRemove(entry.Key, out _);
        }
    }
}
