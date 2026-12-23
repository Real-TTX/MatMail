using System.Collections.Concurrent;

namespace MatMail.Services;

/// <summary>
/// Everything the session cookie principal is built from: loaded from the database, refreshed every few seconds. What comes after
/// <c>ConversationView</c> is not in the principal: <see cref="CurrentUser"/> reads it from the request.
/// </summary>
/// <param name="Roles">The roles in the tenant the session has open.</param>
/// <param name="Companies">The tenants the person belongs to, home first.</param>
/// <param name="IsGuest">The open tenant is not the home of the person, but they are a member of it.</param>
/// <param name="HasMailbox">There is a mailbox in the open tenant that is theirs or that they fully control.</param>
/// <param name="OtherCompanies">For a platform administrator: tenants they do not belong to; more than the switcher shows at once when there are that many.</param>
public sealed record SessionSnapshot(
    long UserId,
    long TenantId,
    string TenantName,
    long HomeTenantId,
    string AccountName,
    string DisplayName,
    bool IsSystemAdmin,
    bool MustChangePassword,
    string[] Permissions,
    string? ThemeMode,
    string? ThemeAccent,
    string? Culture,
    string? TextSize,
    string? Density,
    string? TimeZone,
    bool ShowPreviews,
    DateTime ExpiresDate,
    bool TwoFactorEnabled,
    bool TwoFactorRequired,
    string? ReadingPane = null,
    bool ConversationView = false,
    string? Email = null,
    string? HomeTenantName = null,
    IReadOnlyList<RoleLabel>? Roles = null,
    IReadOnlyList<CompanyChoice>? Companies = null,
    int OpenInvitations = 0,
    bool IsGuest = false,
    bool HasMailbox = false,
    IReadOnlyList<CompanyChoice>? OtherCompanies = null);

/// <summary>
/// Short-lived cache in front of the session table, so the mail client's frequent background requests do not each cost a
/// database round trip. Changing a user, role or session calls <see cref="InvalidateUser"/> / <see cref="Invalidate"/>.
/// </summary>
public sealed class SessionCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, (SessionSnapshot Snapshot, DateTime LoadedAt)> _entries = new();

    public bool TryGet(Guid token, out SessionSnapshot snapshot)
    {
        if (_entries.TryGetValue(token, out var entry) && DateTime.UtcNow - entry.LoadedAt < Lifetime)
        {
            snapshot = entry.Snapshot;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public void Set(Guid token, SessionSnapshot snapshot) => _entries[token] = (snapshot, DateTime.UtcNow);

    public void Invalidate(Guid token) => _entries.TryRemove(token, out _);

    public void InvalidateUser(long userId)
    {
        foreach (var pair in _entries.Where(e => e.Value.Snapshot.UserId == userId).ToList())
        {
            _entries.TryRemove(pair.Key, out _);
        }
    }

    /// <summary>Forget everything (roles changed: any user may be affected).</summary>
    public void Clear() => _entries.Clear();
}
