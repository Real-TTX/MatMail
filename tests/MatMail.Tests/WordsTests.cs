using System.Text.RegularExpressions;
using MatMail.Tests.Support;

namespace MatMail.Tests;

/// <summary>
/// One language in the whole application: "Sie", the words people know (company, person, username) and short sentences. The German texts are those in use
/// (<c>node tools/i18n.mjs prune</c>). A list of exceptions only gets shorter: what is no exception any more has to leave it.
/// </summary>
public partial class WordsTests
{
    private static readonly Dictionary<string, string> German = AppSource.German();

    [Fact]
    public void German_texts_say_Sie()
        => AssertNone(German.Where(t => Du().IsMatch(t.Value) || DuImperative().IsMatch(t.Value)));

    /// <summary>Words the pages gave up: a tenant is a company, a login name is a username, a delegate has access.</summary>
    [Fact]
    public void No_text_uses_a_word_that_was_given_up()
        => AssertNone(German.Where(t => OldGerman().IsMatch(t.Value) || OldEnglish().IsMatch(t.Key)),
            "Manages everything inside this tenant.");   // the description of the built-in role as it is stored in the database

    [Fact]
    public void One_and_several_have_a_text_each()
        => AssertNone(German.Where(t => OneOrSeveral().IsMatch(t.Key) || OneOrSeveral().IsMatch(t.Value)),
            "{0} attachment(s)", "{0} message(s) sent or saved.");   // the mail client

    [Fact]
    public void A_German_text_is_short()
        => AssertNone(German.Where(t => t.Value.Length > 120));

    private static void AssertNone(IEnumerable<KeyValuePair<string, string>> found, params string[] exceptions)
    {
        var texts = found.ToDictionary();
        Assert.True(German.Count > 1500, "the texts were not read");
        Assert.True(texts.Keys.All(exceptions.Contains), string.Join("\n", texts.Where(t => !exceptions.Contains(t.Key)).Select(t => $"{t.Key} = {t.Value}")));
        Assert.True(exceptions.All(texts.ContainsKey), "No exception any more: " + string.Join(", ", exceptions.Where(e => !texts.ContainsKey(e))));
    }

    [GeneratedRegex(@"(?<!\p{L})(du|dein|deine|deinen|deinem|deiner|deines|dir|dich)(?!\p{L})", RegexOptions.IgnoreCase)]
    private static partial Regex Du();

    [GeneratedRegex("""(^|[.!?:] |, |und |oder )(Wähle|Gib|Versuche(?= \p{Ll})|Lege|Trage|Öffne|Melde|Prüfe|Klicke|Ziehe|Warte|Lass|Lasse|Nimm|Setze|Schalte|Richte|Lies|Achte|Füge|Verwende|Benutze|Nutze|Speichere|Lösche|Starte|Installiere|Tippe|Drücke|Schließe|Sieh|Ändere|Erstelle|Verbinde|Trenne|Entferne|Bestätige|Kopiere|Hake)(?!\p{L})""")]
    private static partial Regex DuImperative();

    [GeneratedRegex("Mandant|Vertret|Anmeldename|Systemadministrator|Verbundene[sn]? Kont|Mailkont|Smarthost|Synchronisi")]
    private static partial Regex OldGerman();

    [GeneratedRegex(@"\b(tenants?|delegat\w*|login names?|sign-in names?|connected accounts?|smart host|system administrators?|synchronis\w*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OldEnglish();

    [GeneratedRegex(@"\w\(\w{1,3}\)|\w/-?(en|n|e|s)\b")]
    private static partial Regex OneOrSeveral();
}
