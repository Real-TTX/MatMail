namespace MatMail.Data;

/// <summary>
/// An app of the person (MatMail for the desktop, for the phone) that signed in in the browser and got a key of its own. The key opens the API for apps
/// (<c>/api/apps/v1</c>) and nothing else, until the person disconnects it or their sessions end.
/// </summary>
public class AppDevice : AuditedEntity
{
    public long UserId { get; set; }

    /// <summary>SHA-256 of the key, lowercase hex: all that is kept of it.</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>What the program calls itself (<c>matmail-desktop</c>, <c>matmail-ios</c>).</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>What the person sees in the list ("iPhone of Anna").</summary>
    public string DeviceName { get; set; } = string.Empty;

    public DateTime? LastUsedDate { get; set; }
    public string? LastUsedIp { get; set; }
}
