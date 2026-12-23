using System.Net;
using MatMail.Data;
using MatMail.Services;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Messaging;

/// <summary>
/// The smart-host rules: which clients may send through the server without signing in, and as whom. A client whose address lies in
/// the network of an enabled <see cref="RelayRule"/> is trusted for that rule's tenant.
/// </summary>
public sealed class RelayPolicy
{
    private readonly MatMailDbContext _db;

    public RelayPolicy(MatMailDbContext db) => _db = db;

    /// <summary>
    /// May a trusted client of this rule send as this address? With "allowed sender domains" only those domains count; without, the
    /// domains registered for the rule's tenant. A domain that is confirmed for another tenant never counts, whatever the rule says.
    /// </summary>
    public async Task<bool> IsSenderAllowedAsync(RelayRule rule, string senderAddress, CancellationToken cancel = default)
    {
        string domain = MailAddresses.DomainOf(MailAddresses.Normalize(senderAddress));
        if (domain.Length == 0)
        {
            // The empty sender "<>" is only used for bounce messages; trusted networks may send them too.
            return string.IsNullOrWhiteSpace(senderAddress);
        }

        if (await ForeignDomainAsync([domain], rule.TenantId, cancel) is not null)
        {
            return false;
        }

        if (rule.AllowedSenderDomains.Length > 0)
        {
            return rule.AllowedSenderDomains.Any(d => string.Equals(d.Trim(), domain, StringComparison.OrdinalIgnoreCase));
        }

        return await _db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == rule.TenantId && d.Name == domain && d.IsActive, cancel);
    }

    /// <summary>The first of the domains that is confirmed for another tenant than this one, or null: nobody but that tenant sends as it.</summary>
    public Task<string?> ForeignDomainAsync(IReadOnlyCollection<string> domains, long tenantId, CancellationToken cancel = default)
        => _db.Domains.IgnoreQueryFilters().Where(d => domains.Contains(d.Name) && d.TenantId != tenantId && d.VerifiedDate != null)
            .OrderBy(d => d.Name).Select(d => d.Name).FirstOrDefaultAsync(cancel);

    /// <summary>Does the address lie in the network ("192.168.1.5", "192.168.1.0/24", "fd00::/8")?</summary>
    public static bool Matches(string network, IPAddress address)
    {
        if (!TryParseNetwork(network, out IPNetwork parsed))
        {
            return false;
        }

        IPAddress candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return parsed.Contains(candidate);
    }

    /// <summary>Parses a single address or a CIDR range; a single address becomes /32 (IPv4) or /128 (IPv6).</summary>
    public static bool TryParseNetwork(string? text, out IPNetwork network)
    {
        network = default;
        string value = (text ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return false;
        }

        if (!value.Contains('/'))
        {
            if (!IPAddress.TryParse(value, out IPAddress? single))
            {
                return false;
            }

            value += single.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128";
        }

        return IPNetwork.TryParse(value, out network);
    }

    /// <summary>The canonical text of a valid network, or null.</summary>
    public static string? Normalize(string? text)
        => TryParseNetwork(text, out IPNetwork network) ? network.ToString() : null;
}
