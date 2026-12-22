using System.Data.Common;
using System.Text.Json;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

/// <summary>
/// The address of the web interface for a link that is mailed. The name in a request is whatever the caller wrote into it: a link built from it would
/// carry its secret to a server of their choice. So only addresses count that a platform administrator has opened MatMail under; they are remembered
/// here and in the database, without a query per request.
/// </summary>
public sealed class WebAddress(
    IServiceScopeFactory scopes, IHttpContextAccessor http, AppConfig config, ILogger<WebAddress> logger, MatPlatformSettings? platform = null)
{
    private const int Kept = 5;

    private readonly SemaphoreSlim _oneWriter = new(1, 1);
    private volatile string[]? _known;   // the newest first; null: not read yet

    /// <summary>
    /// The address links lead to, without a slash at the end: the one the platform says (<c>MAT_PUBLIC_URL</c>), the one of this request when it is
    /// known, the newest known one that can be reached from outside, or the name of the server.
    /// </summary>
    public async Task<string> ForLinksAsync(CancellationToken cancel = default)
    {
        if (platform?.AppPublicUrl is { } published && Parse(published) is not null)
        {
            return published;
        }

        string[] known = await KnownAsync(cancel);
        string? here = http.HttpContext is { } context ? AddressOf(context.Request) : null;
        return here is not null && known.Contains(here) ? here
            : known.FirstOrDefault(address => ServerName.IsPublicName(new Uri(address).Host))
              ?? "https://" + (string.IsNullOrWhiteSpace(config.Server.Hostname) ? "localhost" : config.Server.Hostname);
    }

    /// <summary>Remembers the address of this request. Only for one of a platform administrator (<see cref="ServerNameMiddleware"/>).</summary>
    public async Task LearnAsync(HttpRequest request)
    {
        if (AddressOf(request) is not { } address || (await KnownAsync()).FirstOrDefault() == address)
        {
            return;
        }

        await _oneWriter.WaitAsync();
        try
        {
            string[] known = _known ?? [];
            string[] now = [address, .. known.Where(other => other != address).Take(Kept - 1)];
            if (!known.Contains(address))
            {
                await SaveAsync(now);   // not when only the order changes: somebody with two windows would write with every page
            }

            _known = now;
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogWarning(ex, "The web address could not be remembered");
        }
        finally
        {
            _oneWriter.Release();
        }
    }

    private async Task<string[]> KnownAsync(CancellationToken cancel = default)
    {
        if (_known is { } known)
        {
            return known;
        }

        await _oneWriter.WaitAsync(cancel);
        try
        {
            return _known ??= await ReadAsync(cancel);
        }
        finally
        {
            _oneWriter.Release();
        }
    }

    private async Task<string[]> ReadAsync(CancellationToken cancel)
    {
        using IServiceScope scope = SystemScope();
        string? stored = await SystemSettings.GetAsync(scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), SystemSettings.WebAddresses, cancel);
        try
        {
            return (stored is null ? null : JsonSerializer.Deserialize<string[]>(stored))?.Where(address => Parse(address) is not null).ToArray() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task SaveAsync(string[] addresses)
    {
        using IServiceScope scope = SystemScope();
        await SystemSettings.SetAsync(scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), SystemSettings.WebAddresses, JsonSerializer.Serialize(addresses));
    }

    private IServiceScope SystemScope()
    {
        IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return scope;
    }

    private static string? AddressOf(HttpRequest request) => Parse($"{request.Scheme}://{request.Host.ToUriComponent()}")?.GetLeftPart(UriPartial.Authority);

    private static Uri? Parse(string? address)
        => Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.UserInfo.Length == 0 ? uri : null;
}
