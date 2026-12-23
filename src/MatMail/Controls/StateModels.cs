using MatMail.Data;

namespace MatMail.Controls;

/// <summary>
/// The model of <c>_StoredText</c>: a stored sentence in the language of the page, and closed below it what the other side answered word by word.
/// </summary>
/// <param name="Text">What is stored: a line of the activity log, the last answer of an account, a delivery or a backup.</param>
/// <param name="More">What the log keeps below its line.</param>
public sealed record StoredText(string? Text, string? More = null);

/// <summary>The model of <c>_DeliveryState</c>: an outgoing message, and how often it was tried (one that failed before waits for its next attempt).</summary>
public sealed record DeliveryState(OutboundStatus Status, int Attempts);

/// <summary>The model of <c>_CheckState</c>: how the last run of a schedule or the last check of a target ended (null: there was none).</summary>
public sealed record CheckState(bool? Ok, DateTime? When);
