using MatMail.Services;

namespace MatMail.Pages.Platform;

/// <summary>
/// The people of other companies who have an unconfirmed address of a domain, as a platform administrator reads it before the domain is confirmed and on the
/// page of the domain (<c>_PeopleElsewhere.cshtml</c>).
/// </summary>
public sealed record PeopleElsewhere(IReadOnlyList<UnconfirmedElsewhere> All)
{
    /// <summary>So many names are shown; the next ones come up when these are cleared up.</summary>
    private const int MaxShown = 5;

    public static readonly string Sentence = Texts.TextKey("People of other companies have an unconfirmed e-mail of this domain:");

    public IEnumerable<UnconfirmedElsewhere> Shown => All.Take(MaxShown);
    public string More => All.Count > MaxShown ? $" +{All.Count - MaxShown}" : string.Empty;
    public string Names => string.Join(", ", Shown.Select(NameOf)) + More;

    public static string NameOf(UnconfirmedElsewhere person) => $"{person.Name} ({person.Company})";
}
