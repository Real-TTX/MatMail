using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MatMail.Data;
using MatMail.Directories;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

public enum SignInStatus
{
    Success,
    InvalidCredentials,
    LockedOut,
    Disabled,
}

/// <summary>Where the credentials are used: the web sign-in page (password, then a code if two-factor authentication is on) or a mail protocol.</summary>
public enum SignInPurpose
{
    Web,

    /// <summary>IMAP and SMTP cannot ask for a second factor: with two-factor authentication on or required they take app passwords only.</summary>
    Protocol,
}

/// <summary>What was accepted as the credential.</summary>
public enum SignInMethod
{
    Password,
    AppPassword,
}

/// <param name="TwoFactor">The state of the user, when the credentials were right.</param>
/// <param name="SecondFactorPending">Web sign-in only: the password was right, the session may only be created after a code.</param>
/// <param name="AppPasswordId">The app password that was used (a protocol sign-in with <see cref="SignInMethod.AppPassword"/>).</param>
/// <param name="CompanyId">The tenant of the person's own mailbox whose address was typed as the name, else null.</param>
/// <param name="PasswordMark">Which password it was (<see cref="SignInService.MarkOf"/>), for a connection that stays open; null: an app password.</param>
public sealed record SignInOutcome(
    SignInStatus Status,
    User? User,
    TwoFactorStatus? TwoFactor = null,
    SignInMethod Method = SignInMethod.Password,
    bool SecondFactorPending = false,
    long? AppPasswordId = null,
    long? CompanyId = null,
    string? PasswordMark = null)
{
    public bool Succeeded => Status == SignInStatus.Success;
}

/// <summary>
/// Local sign-in: checks passwords and app passwords (also for IMAP/SMTP clients), keeps the server-side session table and issues the
/// session cookie. The cookie only carries the session token; the row in <c>UserSession</c> decides whether it is valid,
/// which is why sessions survive a container restart.
/// </summary>
public sealed class SignInService
{
    public const int MinPasswordLength = 10;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(14);

    /// <summary>Fixed text (a localization key) for everything that is refused because the account is locked.</summary>
    public const string LockedMessage = "Too many failed attempts. Please try again in a few minutes.";

    public const string WrongPasswordMessage = "The password is wrong.";

    /// <summary>For somebody who is switched off, or whose tenant is. Only said after the right password: before it, it would tell a stranger that the account exists.</summary>
    public const string NotActiveMessage = "Your account is not active here. Ask your administrator.";

    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(5);

    private readonly MatMailDbContext _db;
    private readonly AccountNames _names;
    private readonly IHttpContextAccessor _http;
    private readonly PasswordHasher<User> _hasher;
    private readonly SessionCache _cache;
    private readonly ActivityLogger _log;
    private readonly TwoFactorPolicy _twoFactor;
    private readonly AppPasswordService _appPasswords;
    private readonly DirectoryProvisioner _directories;

    // Verified against when nobody has the name or the person has no password here, so that both cost as much time as a wrong password. Made once:
    // making it costs as much as a check.
    private static readonly User TimingUser = new() { Username = "timing" };
    private static readonly Lazy<string> TimingHash = new(() => new PasswordHasher<User>().HashPassword(TimingUser, "timing-only-password"));

    public SignInService(
        MatMailDbContext db,
        AccountNames names,
        IHttpContextAccessor http,
        PasswordHasher<User> hasher,
        SessionCache cache,
        ActivityLogger log,
        TwoFactorPolicy twoFactor,
        AppPasswordService appPasswords,
        DirectoryProvisioner directories)
    {
        _db = db;
        _names = names;
        _http = http;
        _hasher = hasher;
        _cache = cache;
        _log = log;
        _twoFactor = twoFactor;
        _appPasswords = appPasswords;
        _directories = directories;
    }

    public Task<bool> AnyUsersExistAsync() => _db.Users.IgnoreQueryFilters().AnyAsync();

    public string HashPassword(User user, string password) => _hasher.HashPassword(user, password);

    /// <summary>
    /// Says which password an open connection signed in with, without holding its hash: another mark is another password. Somebody a directory signs in gets
    /// another one when they are switched to it or it is deleted, not when the directory changes the password.
    /// </summary>
    public static string MarkOf(string passwordHash) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)));

    /// <summary>Fixed text (a localization key); keep the number in sync with <see cref="MinPasswordLength"/>.</summary>
    public const string PasswordTooShortMessage = "The password must have at least 10 characters.";

    public static string? ValidatePasswordStrength(string? password)
        => string.IsNullOrEmpty(password) || password.Length < MinPasswordLength ? PasswordTooShortMessage : null;

    /// <summary>The account is locked after too many failures (see <see cref="RegisterFailureAsync"/>).</summary>
    public static bool IsLocked(User user, DateTime now) => user.LockedUntilDate is DateTime lockedUntil && lockedUntil > now;

    /// <summary>
    /// Checks a name (see <see cref="AccountNames.FindAsync"/>) and a password or app password. Used by the web sign-in page and the account
    /// pages (<see cref="SignInPurpose.Web"/>: the password only; with two-factor authentication on, the code is a second step and the failures stay counted until it is done)
    /// and by the IMAP and SMTP servers (<see cref="SignInPurpose.Protocol"/>: an app password, or the password while two-factor
    /// authentication is neither on nor required). App passwords are never accepted for the web.
    /// </summary>
    /// <param name="companyId">
    /// The company whose sign-in page it is: somebody new is looked for in its directories only (<see cref="DirectoryProvisioner.SignInNewAsync"/>), and an address
    /// nobody has confirmed means nobody of the directory of another company.
    /// </param>
    public async Task<SignInOutcome> ValidateCredentialsAsync(
        string? loginName, string? password, string? remoteIp = null, SignInPurpose purpose = SignInPurpose.Web, long? companyId = null)
    {
        string name = AccountNames.Normalize(loginName);
        password ??= string.Empty;
        DateTime now = DateTime.UtcNow;

        NameHit? hit = await _names.FindAsync(name, companyId);
        User? user = hit?.User;

        // Nobody of this name here: a directory may know them (and then lets them in with their password, which is checked right there).
        bool verifiedByDirectory = false;
        if (user is null && name.Length > 0 && await _directories.AnyOpenDirectoryAsync())
        {
            user = await _directories.SignInNewAsync(name, password, companyId, remoteIp);
            verifiedByDirectory = user is not null;
        }

        if (user is null)
        {
            if (purpose == SignInPurpose.Protocol)
            {
                await _appPasswords.FindMatchAsync(TimingUser, password);   // nobody has one: only the work somebody with an account causes
            }

            RefuseInTheSameTime(password);
            await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in failed: unknown user '{Truncate(name)}'.", remoteIp: remoteIp);
            return new SignInOutcome(SignInStatus.InvalidCredentials, null);
        }

        if (IsLocked(user, now))
        {
            return await RefuseLockedAsync(user, remoteIp);
        }

        TwoFactorStatus twoFactor = await _twoFactor.GetStatusAsync(user);
        CredentialCheck check = verifiedByDirectory
            ? purpose == SignInPurpose.Protocol && twoFactor.ProtocolsNeedAppPassword   // known all along, but by another login of theirs in the directory
                ? new CredentialCheck(PasswordVerificationResult.Failed, PasswordRefused: true)
                : new CredentialCheck(PasswordVerificationResult.Success)
            : purpose == SignInPurpose.Protocol
                ? await CheckProtocolCredentialsAsync(user, password, twoFactor)
                : new CredentialCheck(await VerifyPasswordAsync(user, password, mayRemember: false));
        if (!check.Accepted)
        {
            // A right password that the protocol does not take any more (two-factor authentication came) is no guess: counting it would
            // lock people out of the web, where they have to go to create their app password, every time an old mail program retries.
            if (!(check.PasswordRefused ? await IsStillOpenAsync(user.Id, now) : await RegisterFailureAsync(user.Id, now)))
            {
                return await RefuseLockedAsync(user, remoteIp);
            }

            await _log.WarnAsync(ActivityCategory.Auth, check.FailureMessage(user), tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
            return new SignInOutcome(SignInStatus.InvalidCredentials, null);
        }

        if (!await CanSignInAsync(user))
        {
            await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in refused: '{user.AccountName}' is disabled.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
            return new SignInOutcome(SignInStatus.Disabled, null);
        }

        // With a second step to come the sign-in is not complete: the failures stay counted, so codes cannot be guessed by passing
        // the password step again and again. The second step forgets them (CompleteSignInAsync).
        bool secondFactorPending = purpose == SignInPurpose.Web && twoFactor.Enabled;
        string? newHash = check.Verification == PasswordVerificationResult.SuccessRehashNeeded ? _hasher.HashPassword(user, password) : null;
        if (!await RecordSuccessAsync(user, newHash, completed: !secondFactorPending, now))
        {
            return await RefuseLockedAsync(user, remoteIp);
        }

        if (check.AppPassword is not null)
        {
            await _appPasswords.RecordUseAsync(check.AppPassword, remoteIp, now);
        }

        return new SignInOutcome(
            SignInStatus.Success, user, twoFactor, check.Method, secondFactorPending, check.AppPassword?.Id, hit?.MailboxCompanyId, check.AppPassword is null ? MarkOf(newHash ?? user.PasswordHash) : null);
    }

    private async Task<SignInOutcome> RefuseLockedAsync(User user, string? remoteIp)
    {
        await _log.WarnAsync(ActivityCategory.Auth, $"Sign-in refused: '{user.AccountName}' is locked.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
        return new SignInOutcome(SignInStatus.LockedOut, null);
    }

    /// <summary>
    /// Writes what a right password changes, in one statement and not through the tracked user: whoever is signed in may work in another tenant,
    /// whose context refuses to write this row, and a password that was changed meanwhile must not be replaced by the old one in a new form.
    /// </summary>
    /// <param name="newHash">The password hashed the way it is done today, when its hash is from before; null: it stays.</param>
    /// <param name="completed">No second step is to come: the failures are forgotten and the time is noted.</param>
    /// <returns>False: the account has been locked meanwhile, the password does not count (<see cref="IsStillOpenAsync"/>).</returns>
    private async Task<bool> RecordSuccessAsync(User user, string? newHash, bool completed, DateTime now)
    {
        string oldHash = user.PasswordHash;
        return await NotLocked(user.Id, now).ExecuteUpdateAsync(set =>
        {
            set.SetProperty(u => u.UpdateDate, now);
            if (newHash is not null)
            {
                set.SetProperty(u => u.PasswordHash, u => u.PasswordHash == oldHash ? newHash : u.PasswordHash);
            }

            if (completed)
            {
                set.SetProperty(u => u.FailedLoginCount, 0).SetProperty(u => u.LockedUntilDate, (DateTime?)null).SetProperty(u => u.LastLoginDate, now);
            }
        }) == 1;
    }

    /// <summary>
    /// The password of the person: checked against the hash here, or – for somebody a directory signs in – by the directory. Somebody without a
    /// password here is refused whatever they type, and it takes as long as a wrong one.
    /// <paramref name="mayRemember"/>: a success of the last minutes counts (IMAP and SMTP clients sign in all the time).
    /// </summary>
    private async Task<PasswordVerificationResult> VerifyPasswordAsync(User user, string password, bool mayRemember)
    {
        if (user.DirectoryId is null)
        {
            return user.HasPassword ? _hasher.VerifyHashedPassword(user, user.PasswordHash, password) : RefuseInTheSameTime(password);
        }

        return await _directories.VerifyAsync(user, password, mayRemember) ? PasswordVerificationResult.Success : PasswordVerificationResult.Failed;
    }

    /// <summary>Does the work of a password check and refuses, whatever was typed.</summary>
    private PasswordVerificationResult RefuseInTheSameTime(string password)
    {
        _hasher.VerifyHashedPassword(TimingUser, TimingHash.Value, password);
        return PasswordVerificationResult.Failed;
    }

    /// <summary>
    /// IMAP and SMTP: an app password is always good. The account password only counts while two-factor authentication is neither on nor
    /// required, because these protocols cannot ask for a code. The same work is done whatever the user has, so the time taken says
    /// nothing about it (and the answer to the client is the same too).
    /// </summary>
    private async Task<CredentialCheck> CheckProtocolCredentialsAsync(User user, string password, TwoFactorStatus twoFactor)
    {
        AppPassword? appPassword = await _appPasswords.FindMatchAsync(user, password);
        if (appPassword is not null)
        {
            return new CredentialCheck(PasswordVerificationResult.Success, SignInMethod.AppPassword, appPassword);
        }

        PasswordVerificationResult verification = await VerifyPasswordAsync(user, password, mayRemember: true);
        return verification != PasswordVerificationResult.Failed && twoFactor.ProtocolsNeedAppPassword
            ? new CredentialCheck(PasswordVerificationResult.Failed, PasswordRefused: true)
            : new CredentialCheck(verification);
    }

    /// <summary>What a credential check found. A refused password (right, but not good enough here) is told apart for the log only.</summary>
    private sealed record CredentialCheck(
        PasswordVerificationResult Verification,
        SignInMethod Method = SignInMethod.Password,
        AppPassword? AppPassword = null,
        bool PasswordRefused = false)
    {
        public bool Accepted => Verification != PasswordVerificationResult.Failed;

        public string FailureMessage(User user)
            => PasswordRefused
                ? $"Sign-in refused: '{user.AccountName}' has two-factor authentication; IMAP and SMTP accept an app password only."
                : $"Sign-in failed: wrong password for '{user.AccountName}'.";
    }

    /// <summary>May this user sign in at all: active, and in a tenant that is switched on (system administrators sign in anyway)?</summary>
    public async Task<bool> CanSignInAsync(User user)
    {
        bool tenantActive = await _db.Tenants.AnyAsync(t => t.Id == user.TenantId && t.IsActive);
        return user.IsActive && user.DirectoryDisabledDate is null && (tenantActive || user.IsSystemAdmin);
    }

    /// <summary>
    /// Counts a failed attempt (wrong password, wrong code, wrong app password): after <see cref="MaxFailedAttempts"/> the account is
    /// locked for <see cref="LockoutDuration"/>, somebody of a directory for as long as the directory is not asked about them. One statement, so
    /// guesses that run in parallel cannot overwrite each other's count.
    /// </summary>
    /// <returns>False: the account has been locked meanwhile, and the answer has to be that and nothing else (<see cref="IsStillOpenAsync"/>).</returns>
    public async Task<bool> RegisterFailureAsync(long userId, DateTime now)
    {
        DateTime lockUntil = now + LockoutDuration;
        DateTime lockUntilInDirectory = now + DirectoryAttemptLimiter.Window;
        int limit = MaxFailedAttempts;
        return await NotLocked(userId, now).ExecuteUpdateAsync(set => set
            .SetProperty(u => u.FailedLoginCount, u => u.FailedLoginCount + 1 >= limit ? 0 : u.FailedLoginCount + 1)
            .SetProperty(u => u.LockedUntilDate, u => u.FailedLoginCount + 1 >= limit ? (DateTime?)(u.DirectoryId == null ? lockUntil : lockUntilInDirectory) : u.LockedUntilDate)
            .SetProperty(u => u.UpdateDate, now)) == 1;
    }

    /// <summary>
    /// Whether a right password or code still counts, asked after it was checked. A hundred guesses sent at once all find the account open and are all
    /// checked; without this one of them being right would get in, although the others have locked the account by then. Written and not only read: it
    /// waits for the failures that are being counted at the moment.
    /// </summary>
    public async Task<bool> IsStillOpenAsync(long userId, DateTime now)
        => await NotLocked(userId, now).ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdateDate, now)) == 1;

    private IQueryable<User> NotLocked(long userId, DateTime now)
        => _db.Users.IgnoreQueryFilters().Where(u => u.Id == userId && (u.LockedUntilDate == null || u.LockedUntilDate <= now));

    /// <summary>The second step of a web sign-in was passed: the failures of this attempt are forgotten and the time is noted.</summary>
    public async Task CompleteSignInAsync(long userId, DateTime now)
        => await _db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).ExecuteUpdateAsync(set => set
            .SetProperty(u => u.FailedLoginCount, 0)
            .SetProperty(u => u.LockedUntilDate, (DateTime?)null)
            .SetProperty(u => u.LastLoginDate, now)
            .SetProperty(u => u.UpdateDate, now));

    /// <summary>
    /// Asks a signed-in user for the password again before something sensitive (two-factor settings, app passwords). A wrong password
    /// counts like one at sign-in. Returns an English error text, or null when the password is right.
    /// </summary>
    public async Task<string?> ConfirmPasswordAsync(User user, string? password, string? remoteIp)
    {
        DateTime now = DateTime.UtcNow;
        if (IsLocked(user, now))
        {
            return LockedMessage;
        }

        bool right = await VerifyPasswordAsync(user, password ?? string.Empty, mayRemember: false) != PasswordVerificationResult.Failed;
        if (!(right ? await IsStillOpenAsync(user.Id, now) : await RegisterFailureAsync(user.Id, now)))
        {
            return LockedMessage;
        }

        if (right)
        {
            return null;
        }

        await _log.WarnAsync(ActivityCategory.Auth, $"Password check failed: wrong password for '{user.AccountName}'.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
        return WrongPasswordMessage;
    }

    /// <summary>Creates the session row and the cookie for an already verified user.</summary>
    /// <param name="identityToken">After a sign-in through MatIdentity: its ID token, kept with the session for the sign-out there.</param>
    /// <param name="identitySessionId">After a sign-in through MatIdentity: its session (the claim <c>sid</c>), so that a back-channel logout can end this session.</param>
    /// <param name="tenantId">Where the session is to start: the tenant of the sign-in page or of the mailbox whose address was typed. Only when the person belongs to it, else at home.</param>
    /// <returns>The tenant the session started in.</returns>
    public async Task<long> SignInAsync(User user, bool persistent = true, string? identityToken = null, string? identitySessionId = null, long? tenantId = null)
    {
        HttpContext http = _http.HttpContext ?? throw new InvalidOperationException("No active HttpContext.");
        DateTime now = DateTime.UtcNow;

        // Not by the right of a platform administrator: they go into other tenants knowingly, never by an address they signed in at.
        long start = tenantId is long asked ? await ResolveActiveTenantAsync(user, asked) : user.TenantId;

        string userAgent = http.Request.Headers.UserAgent.ToString();
        var session = new UserSession
        {
            Token = Guid.NewGuid(),
            UserId = user.Id,
            TenantId = start,
            ExpiresDate = now + SessionLifetime,
            LastSeenDate = now,
            IpAddress = http.ClientAddress(),
            UserAgent = userAgent.Length == 0 ? null : userAgent[..Math.Min(userAgent.Length, 512)],
            IdentityToken = string.IsNullOrEmpty(identityToken) ? null : identityToken,
            IdentitySessionId = string.IsNullOrEmpty(identitySessionId) || identitySessionId.Length > IdentitySessionService.MaxSessionIdLength ? null : identitySessionId,
            CreateUserId = user.Id,
        };

        _db.UserSessions.Add(session);
        await _db.SaveChangesAsync();

        SessionSnapshot snapshot = (await LoadSnapshotAsync(session.Token, touch: false))!;
        _cache.Set(session.Token, snapshot);

        await http.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            BuildPrincipal(snapshot, session.Token),
            new AuthenticationProperties { IsPersistent = persistent, ExpiresUtc = session.ExpiresDate });

        string how = session.IdentityToken is null ? string.Empty : " through MatIdentity";
        await _log.InfoAsync(ActivityCategory.Auth, $"'{user.AccountName}' signed in{how}.", tenantId: user.TenantId, userId: user.Id, remoteIp: session.IpAddress);
        return snapshot.TenantId;
    }

    /// <summary>
    /// Ends the session of this request (the row and the cookie). Returns the ID token of MatIdentity when the session came from a sign-in
    /// there, so that the sign-out page can end the session at MatIdentity as well; null otherwise.
    /// </summary>
    public async Task<string?> SignOutAsync()
    {
        HttpContext http = _http.HttpContext ?? throw new InvalidOperationException("No active HttpContext.");
        string? identityToken = null;
        if (Guid.TryParse(http.User.FindFirstValue(AppClaims.SessionToken), out Guid token))
        {
            identityToken = await _db.UserSessions.Where(s => s.Token == token).Select(s => s.IdentityToken).FirstOrDefaultAsync();
            await RevokeAsync(token);
        }

        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return identityToken;
    }

    /// <summary>Deletes a session; the cookie that carries its token stops working immediately.</summary>
    public async Task RevokeAsync(Guid token)
    {
        await _db.UserSessions.Where(s => s.Token == token).ExecuteDeleteAsync();
        _cache.Invalidate(token);
    }

    /// <summary>
    /// Loads what the principal is built from. Returns null when the session is unknown, expired, or the user is disabled.
    /// With <paramref name="touch"/> the session is kept alive (sliding expiration) at most every few minutes.
    /// </summary>
    public async Task<SessionSnapshot?> LoadSnapshotAsync(Guid token, bool touch = true)
    {
        DateTime now = DateTime.UtcNow;
        UserSession? session = await _db.UserSessions.FirstOrDefaultAsync(s => s.Token == token);
        if (session is null || session.ExpiresDate < now)
        {
            return null;
        }

        // The rule of the sign-in goes on for as long as the session does: whose home tenant is switched off is out, also where they are a guest.
        User? user = await _db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId);
        if (user is null || !await CanSignInAsync(user))
        {
            return null;
        }

        // System administrators work in any tenant; everybody else in their home tenant or in one they are a member of (the session
        // asks for a tenant, this decides, and a membership that ended or a tenant that was switched off sends them home).
        long tenantId = user.IsSystemAdmin ? session.TenantId : await ResolveActiveTenantAsync(user, session.TenantId);
        SessionSnapshot? snapshot = await SnapshotOfAsync(user, tenantId, session.ExpiresDate);
        if (snapshot is not null && touch && session.LastSeenDate < now - TouchInterval)
        {
            session.LastSeenDate = now;
            session.ExpiresDate = now + SessionLifetime;
            await _db.SaveChangesAsync();
            snapshot = snapshot with { ExpiresDate = session.ExpiresDate };
        }

        return snapshot;
    }

    /// <summary>
    /// The person a connected app acts for, as they are now; null: they may not sign in any more. An app has no company open: every request names one, and
    /// only one the person belongs to counts, for platform administrators too (they go into other companies knowingly, in the browser). Else it is home.
    /// </summary>
    public async Task<SessionSnapshot?> LoadForAppAsync(long userId, long? company)
    {
        User? user = await _db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        return user is null || !await CanSignInAsync(user)
            ? null
            : await SnapshotOfAsync(user, company is long asked ? await ResolveActiveTenantAsync(user, asked) : user.TenantId, DateTime.MaxValue);
    }

    private async Task<SessionSnapshot?> SnapshotOfAsync(User user, long tenantId, DateTime expires)
    {
        Tenant? tenant = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId);
        if (tenant is null && tenantId != user.TenantId)
        {
            // The tenant a platform administrator had open was deleted: they go home instead of being signed out.
            tenant = await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == user.TenantId);
        }

        if (tenant is null || (!tenant.IsActive && !user.IsSystemAdmin))
        {
            return null;
        }

        // The permissions are those of the roles of the tenant the user works in; the roles of the home tenant also count for the
        // second factor (it is their account), a system administrator holds everything anyway.
        bool outside = tenant.Id != user.TenantId && !user.IsSystemAdmin;
        var roles = await _db.UserRoles.IgnoreQueryFilters()
            .Where(ur => ur.UserId == user.Id && (ur.Role!.TenantId == user.TenantId || ur.Role.TenantId == tenant.Id))
            .OrderBy(ur => ur.Role!.Name)
            .Select(ur => new { ur.Role!.TenantId, ur.Role.Name, ur.Role.IsBuiltIn, ur.Role.Permissions, ur.Role.RequiresTwoFactor })
            .ToListAsync();
        var homeRoles = roles.Where(r => r.TenantId == user.TenantId).ToList();
        var activeRoles = outside ? roles.Where(r => r.TenantId == tenant.Id).ToList() : homeRoles;
        string[] permissions = activeRoles.SelectMany(r => r.Permissions).Distinct(StringComparer.Ordinal).ToArray();

        // The policy of the tenant the user belongs to binds them everywhere, the one of a tenant they are a member of while they work
        // there; a system administrator follows that of their own tenant, not the one they are working in right now.
        TwoFactorMode homeMode = tenant.Id == user.TenantId ? tenant.TwoFactorMode : await _twoFactor.GetModeAsync(user.TenantId);
        bool twoFactorEnabled = await _db.UserTotps.AnyAsync(t => t.UserId == user.Id && t.ConfirmedDate != null);
        bool twoFactorRequired = TwoFactorPolicy.IsRequired(homeMode, user.IsSystemAdmin, homeRoles.SelectMany(r => r.Permissions), homeRoles.Any(r => r.RequiresTwoFactor))
            || (outside && TwoFactorPolicy.IsRequired(tenant.TwoFactorMode, false, permissions, activeRoles.Any(r => r.RequiresTwoFactor)));

        List<CompanyChoice> companies = await MembershipService.CompaniesOfAsync(_db, user);
        bool isGuest = tenant.Id != user.TenantId && await IsMemberAsync(user.Id, tenant.Id);
        bool hasMailbox = await _db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenant.Id && m.IsActive
            && (m.OwnerUserId == user.Id || _db.MailboxPermissions.Any(p => p.MailboxId == m.Id && p.UserId == user.Id && p.Access == MailboxAccess.Manage)));

        return new SessionSnapshot(
            user.Id,
            tenant.Id,
            tenant.Name,
            user.TenantId,
            user.AccountName,
            string.IsNullOrWhiteSpace(user.DisplayName) ? user.AccountName : user.DisplayName,
            user.IsSystemAdmin,
            user.MustChangePassword && user.HasPassword,   // nobody can change a password they do not have: the gate would never open
            permissions,
            user.ThemeMode,
            user.ThemeAccent,
            user.Culture,
            user.TextSize,
            user.Density,
            user.TimeZone,
            user.ShowPreviews,
            expires,
            twoFactorEnabled,
            twoFactorRequired,
            user.ReadingPane,
            user.ConversationView,
            user.Email,
            tenant.Id == user.TenantId ? tenant.Name : await _db.Tenants.Where(t => t.Id == user.TenantId).Select(t => t.Name).FirstOrDefaultAsync(),
            roles.Where(r => r.TenantId == tenant.Id).Select(r => RoleLabel.Of(r.Name, r.IsBuiltIn, r.Permissions)).ToList(),
            companies,
            await MembershipService.CountOffersAsync(_db, user),
            isGuest,
            hasMailbox,
            await MembershipService.OthersOfAsync(_db, user, companies, ShellCompanies.ShownAtOnce + 1));
    }

    /// <param name="token">The session; <see cref="Guid.Empty"/> for a connected app, which has none.</param>
    public static ClaimsPrincipal BuildPrincipal(SessionSnapshot snapshot, Guid token, string scheme = CookieAuthenticationDefaults.AuthenticationScheme)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, snapshot.UserId.ToString()),
            new(ClaimTypes.Name, snapshot.AccountName),
            new(AppClaims.DisplayName, snapshot.DisplayName),
            new(AppClaims.TenantId, snapshot.TenantId.ToString()),
            new(AppClaims.TenantName, snapshot.TenantName),
            new(AppClaims.HomeTenantId, snapshot.HomeTenantId.ToString()),
            new(AppClaims.SystemAdmin, snapshot.IsSystemAdmin ? "1" : "0"),
            new(AppClaims.MustChangePassword, snapshot.MustChangePassword ? "1" : "0"),
            new(AppClaims.TwoFactor, snapshot.TwoFactorEnabled ? "1" : "0"),
            new(AppClaims.TwoFactorRequired, snapshot.TwoFactorRequired ? "1" : "0"),
            new(AppClaims.SessionToken, token.ToString()),
        };

        claims.AddRange(snapshot.Permissions.Select(p => new Claim(AppClaims.Permission, p)));
        AddIfSet(claims, AppClaims.ThemeMode, snapshot.ThemeMode);
        AddIfSet(claims, AppClaims.ThemeAccent, snapshot.ThemeAccent);
        AddIfSet(claims, AppClaims.Culture, snapshot.Culture);
        AddIfSet(claims, AppClaims.TextSize, snapshot.TextSize);
        AddIfSet(claims, AppClaims.Density, snapshot.Density);
        AddIfSet(claims, AppClaims.TimeZone, snapshot.TimeZone);
        claims.Add(new Claim(AppClaims.ShowPreviews, snapshot.ShowPreviews ? "1" : "0"));
        AddIfSet(claims, AppClaims.ReadingPane, snapshot.ReadingPane);
        claims.Add(new Claim(AppClaims.ConversationView, snapshot.ConversationView ? "1" : "0"));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
    }

    /// <summary>
    /// Switches the tenant a session works in: system administrators into any tenant, everybody else into their home tenant or a tenant
    /// they are a member of (and that is switched on). This is the one place that decides; the answer is false for anything else.
    /// </summary>
    public async Task<bool> SwitchTenantAsync(Guid token, long tenantId)
    {
        UserSession? session = await _db.UserSessions.FirstOrDefaultAsync(s => s.Token == token);
        User? user = session is null ? null : await _db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId);
        Tenant? target = user is null ? null : await _db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId);
        if (session is null || user is null || target is null || !await MayEnterAsync(user, target))
        {
            return false;
        }

        session.TenantId = tenantId;
        await _db.SaveChangesAsync();
        _cache.Invalidate(token);
        await _log.InfoAsync(ActivityCategory.Auth, $"'{user.AccountName}' switched to the tenant '{target.Name}'.", tenantId: tenantId, userId: user.Id);
        return true;
    }

    /// <summary>The tenant a session really works in: the one it asks for if the user may enter it, else their home tenant.</summary>
    private async Task<long> ResolveActiveTenantAsync(User user, long requested)
        => requested == user.TenantId || !await _db.Tenants.AnyAsync(t => t.Id == requested && t.IsActive) || !await IsMemberAsync(user.Id, requested)
            ? user.TenantId
            : requested;

    private async Task<bool> MayEnterAsync(User user, Tenant target)
        => user.IsSystemAdmin || target.Id == user.TenantId || (target.IsActive && await IsMemberAsync(user.Id, target.Id));

    private Task<bool> IsMemberAsync(long userId, long tenantId)
        => _db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenantId && m.UserId == userId);

    private static void AddIfSet(List<Claim> claims, string type, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            claims.Add(new Claim(type, value));
        }
    }

    private static string Truncate(string value) => value.Length <= 80 ? value : value[..80];
}
