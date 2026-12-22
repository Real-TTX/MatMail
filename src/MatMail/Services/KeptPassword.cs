using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace MatMail.Services;

/// <summary>
/// A password somebody has typed into a form that is shown once more, because it asks something or a field is wrong. The page never carries it in
/// clear text: a hidden field holds it encrypted, for a quarter of an hour and only for the administrator who typed it.
/// </summary>
public sealed class KeptPassword(IDataProtectionProvider protection, CurrentUser current)
{
    /// <summary>The page stood open for too long.</summary>
    public const string Expired = "Enter the password again.";

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private ITimeLimitedDataProtector Protector => protection.CreateProtector("MatMail.KeptPassword.v1", $"user:{current.UserId}").ToTimeLimitedDataProtector();

    /// <summary>What the page takes along, or null when nothing was typed.</summary>
    public string? Keep(string? password) => string.IsNullOrEmpty(password) ? null : Protector.Protect(password, Lifetime);

    /// <summary>What was typed: now, else before. An error (a key) when there was something before that can no longer be read.</summary>
    public (string? Password, string? Error) Read(string? typed, string? kept)
    {
        if (!string.IsNullOrEmpty(typed) || string.IsNullOrEmpty(kept))
        {
            return (typed, null);
        }

        try
        {
            return (Protector.Unprotect(kept), null);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return (null, Expired);
        }
    }
}
