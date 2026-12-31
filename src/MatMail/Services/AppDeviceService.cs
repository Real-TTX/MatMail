using System.Globalization;
using MatMail.Api;
using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>
/// Ends the connected apps of a person where their sessions end: a new password, a changed second factor, an account that was switched off. Always the
/// sessions first: an old session could allow another app in between. An app that was allowed a moment ago and has not fetched its key gets none.
/// </summary>
/// <param name="requests">The apps that wait for their person; null where no web server runs.</param>
public sealed class AppDeviceRevocation(MatMailDbContext db, MatDeviceRequests? requests = null)
{
    public async Task EndAllAsync(long userId, CancellationToken cancel = default)
    {
        requests?.Forget(userId.ToString(CultureInfo.InvariantCulture));
        await db.AppDevices.Where(d => d.UserId == userId).ExecuteDeleteAsync(cancel);
    }
}

/// <summary>The connected apps in the database, for the sign-in of devices of MatPlatform (<see cref="MatDeviceSignIn"/>).</summary>
public sealed class AppDeviceStore(MatMailDbContext db, SignInService signIn, ActivityLogger log, IHttpContextAccessor accessor) : IMatDeviceStore
{
    /// <summary>The person with the rights they have now, in the company the request names (<see cref="MailApi.CompanyHeader"/>), else at home.</summary>
    public async Task<MatDeviceAccount?> AccountAsync(string userId, CancellationToken ct)
    {
        HttpContext? http = accessor.HttpContext;
        long? company = long.TryParse(http?.Request.Headers[MailApi.CompanyHeader].FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long asked) ? asked : null;
        if (!TryId(userId, out long id) || await signIn.LoadForAppAsync(id, company) is not { } snapshot)
        {
            return null;
        }

        if (http is not null)
        {
            CurrentUser.Remember(http, snapshot);
        }

        return new MatDeviceAccount(userId, snapshot.DisplayName, snapshot.Email, SignInService.BuildPrincipal(snapshot, Guid.Empty, MatDeviceSignIn.Scheme));
    }

    public async Task AddAsync(MatDevice device, string keyHash, CancellationToken ct)
    {
        if (!TryId(device.UserId, out long userId))
        {
            throw new ArgumentException(null, nameof(device));
        }

        db.AppDevices.Add(new AppDevice
        {
            UserId = userId,
            KeyHash = keyHash,
            Client = device.Client,
            DeviceName = device.DeviceName,
            LastUsedDate = device.LastUsed?.UtcDateTime,
            LastUsedIp = device.LastAddress,
            CreateUserId = userId,
        });
        await db.SaveChangesAsync(ct);

        (string name, long tenantId) = await WhoAsync(userId, ct);
        await log.InfoAsync(ActivityCategory.Auth, $"'{name}' connected the app on '{device.DeviceName}'.", tenantId: tenantId, userId: userId, remoteIp: device.LastAddress);
    }

    public async Task<MatDevice?> FindAsync(string keyHash, CancellationToken ct)
        => await db.AppDevices.AsNoTracking().FirstOrDefaultAsync(d => d.KeyHash == keyHash, ct) is { } device ? Describe(device) : null;

    public async Task<IReadOnlyList<MatDevice>> ListAsync(string userId, CancellationToken ct)
    {
        if (!TryId(userId, out long id))
        {
            return [];
        }

        List<AppDevice> devices = await db.AppDevices.AsNoTracking().Where(d => d.UserId == id).OrderByDescending(d => d.CreateDate).ToListAsync(ct);
        return [.. devices.Select(Describe)];
    }

    public async Task<bool> RemoveAsync(string userId, string id, CancellationToken ct)
    {
        if (!TryId(userId, out long owner) || !TryId(id, out long deviceId)
            || await db.AppDevices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.UserId == owner, ct) is not { } device
            || await db.AppDevices.Where(d => d.Id == deviceId).ExecuteDeleteAsync(ct) == 0)   // two clicks are one
        {
            return false;
        }

        (string name, long tenantId) = await WhoAsync(owner, ct);
        await log.InfoAsync(ActivityCategory.Auth, $"'{name}' disconnected the app on '{device.DeviceName}'.", tenantId: tenantId, userId: owner, remoteIp: accessor.HttpContext?.ClientAddress());
        return true;
    }

    public async Task TouchAsync(string id, DateTimeOffset now, string? address, CancellationToken ct)
    {
        if (TryId(id, out long deviceId))
        {
            DateTime? used = now.UtcDateTime;
            await db.AppDevices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(set => set.SetProperty(d => d.LastUsedDate, used).SetProperty(d => d.LastUsedIp, address), ct);
        }
    }

    private async Task<(string Name, long TenantId)> WhoAsync(long userId, CancellationToken ct)
    {
        User user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == userId, ct);
        return (user.AccountName, user.TenantId);
    }

    private static MatDevice Describe(AppDevice device) => new(
        device.Id.ToString(CultureInfo.InvariantCulture),
        device.UserId.ToString(CultureInfo.InvariantCulture),
        device.Client,
        device.DeviceName,
        new DateTimeOffset(device.CreateDate, TimeSpan.Zero),
        device.LastUsedDate is { } used ? new DateTimeOffset(used, TimeSpan.Zero) : null,
        device.LastUsedIp);

    private static bool TryId(string text, out long id) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);
}
