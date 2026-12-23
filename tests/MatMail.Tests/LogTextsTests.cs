using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MatMail.Data;
using MatMail.Services;
using Microsoft.Extensions.Localization;

namespace MatMail.Tests;

/// <summary>
/// The activity log and the last answers of accounts, directories, deliveries and backups are stored in English and shown in the language of the
/// page (<see cref="LogTexts"/>). What is checked here is what nobody sees while writing code: a new sentence without a text, a text without German.
/// </summary>
public partial class LogTextsTests
{
    private static readonly string Source = FindSource();

    private static readonly IStringLocalizer German = new Resource(ReadGerman());
    private static readonly IStringLocalizer English = new Resource(new Dictionary<string, string>());

    // ---- the list ----

    [Fact]
    public void Every_sentence_that_is_written_into_the_log_has_a_text()
    {
        var unknown = new List<string>();
        int seen = 0;
        foreach ((string file, string code) in SourceFiles())
        {
            foreach (Match call in LogCall().Matches(code))
            {
                List<string> arguments = Arguments(code, call.Index + call.Length);
                List<string>? sentences = arguments.Select(Literals).FirstOrDefault(found => found.Exists(IsSentence));
                if (sentences is null)
                {
                    // The sentence is made elsewhere in the file: every one of it that has a value in it counts.
                    sentences = call.Groups["on"].Success ? Literals(code).Where(s => s.Contains('\u0001') && IsSentence(s)).ToList() : [];
                }

                seen += sentences.Count;
                unknown.AddRange(sentences.Where(IsSentence).SelectMany(Samples).Where(s => !LogTexts.Knows(s)).Select(s => $"{file}: {s}"));
            }
        }

        Assert.True(seen > 80, $"only {seen} sentences were found: the test no longer reads the source");
        Assert.True(unknown.Count == 0, "Not in Services/LogTexts.cs:\n" + string.Join("\n", unknown.Distinct()));
    }

    [Fact]
    public void Every_reason_that_is_stored_with_an_account_a_directory_a_delivery_or_a_backup_has_a_text()
    {
        var unknown = new List<string>();
        int seen = 0;
        foreach ((string file, string code) in SourceFiles())
        {
            foreach (Match call in StoredReason().Matches(code))
            {
                List<string> sentences = Arguments(code, call.Index + call.Length).SelectMany(Literals).Where(IsSentence).ToList();
                seen += sentences.Count;
                unknown.AddRange(sentences.SelectMany(Samples).Where(s => !LogTexts.Knows(s)).Select(s => $"{file}: {s}"));
            }
        }

        Assert.True(seen > 60, $"only {seen} reasons were found: the test no longer reads the source");
        Assert.True(unknown.Count == 0, "Not in Services/LogTexts.cs:\n" + string.Join("\n", unknown.Distinct()));
    }

    [Fact]
    public void Every_text_has_a_German_one_with_the_same_values()
    {
        Dictionary<string, string> german = ReadGerman();
        foreach ((string stored, string key) in LogTexts.All)
        {
            Assert.True(german.TryGetValue(key, out string? text), $"no German text: {key}");
            Assert.Equal(Numbers(key), Numbers(text));
            Assert.Subset(Numbers(stored).ToHashSet(), Numbers(key).ToHashSet());
            Assert.Equal(Enumerable.Range(0, Numbers(stored).Count), Numbers(stored));   // the values are taken in the order they stand in
        }
    }

    /// <summary>A sentence that begins and ends like another one must not be shown as that other one.</summary>
    [Fact]
    public void Every_stored_sentence_is_found_by_its_own_entry()
    {
        foreach ((string stored, string key) in LogTexts.All)
        {
            object[] values = Numbers(stored).Select(n => (object)$"w{n}").ToArray();
            string sentence = string.Format(Kind().Replace(stored, "}"), values);

            Assert.Equal(string.Format(key, values), LogTexts.Show(sentence, English));
        }
    }

    [Fact]
    public void A_sentence_stands_once_in_the_list()
        => Assert.Empty(LogTexts.All.GroupBy(p => Kind().Replace(p.Stored, "}")).Where(g => g.Count() > 1).Select(g => g.Key));

    // ---- what a page shows ----

    [Theory]
    [InlineData("'peter.holzmann@example.org' signed in through MatIdentity.", "peter.holzmann@example.org hat sich über MatIdentity angemeldet.")]
    [InlineData("'Lena Sommer' got access to the mailbox 'Info': Read, edit and send.", "Lena Sommer hat Zugriff auf das Postfach „Info“ bekommen: Lesen, bearbeiten und senden.")]
    [InlineData("Sign-in through MatIdentity refused: there is no company for a@example.org.", "Anmeldung über MatIdentity abgelehnt: a@example.org gehört hier zu keiner Firma.")]
    [InlineData("MatIdentity set the role of 'Lena Sommer': Mail only.", "MatIdentity hat die Rolle von Lena Sommer gesetzt: Nur E-Mail.")]
    [InlineData("The tenant of the account is deactivated.", "Die Firma dieses Kontos ist ausgeschaltet.")]
    [InlineData("imap.example.org: cannot connect (No such host is known.).", "imap.example.org ist nicht erreichbar.")]
    [InlineData("Strato: imap.example.org: cannot connect (No such host is known.).", "Strato: imap.example.org ist nicht erreichbar.")]
    [InlineData("Strato: 3 new messages; 3 deleted at the provider; more follow in the next run", "Strato: 3 neue Nachrichten; 3 beim Anbieter gelöscht; weitere folgen beim nächsten Mal")]
    [InlineData("Strato: the synchronisation works again (No new messages)", "Strato: Das Abholen klappt wieder (Keine neuen Nachrichten)")]
    [InlineData("folder Sent: over quota; folder Old does not exist at the provider (1 new message; 2 flag changes)", "Ordner Sent: over quota; den Ordner Old gibt es beim Anbieter nicht (1 neue Nachricht; 2 Markierungen geändert)")]
    [InlineData("Delivered to Info (already there), Sales, Lena Sommer (2 rule(s) applied). Unknown recipients: x@example.org.", "Zugestellt an Info (schon vorhanden), Sales, Lena Sommer (angewendete Regeln: 2). Unbekannte Empfänger: x@example.org.")]
    [InlineData("Sent 'Angebot' from a@example.org to b@example.net, c@example.net and 3 more via account 'Strato'.", "„Angebot“ von a@example.org wurde an b@example.net, c@example.net und 3 weitere gesendet (über Strato).")]
    [InlineData("Given up after 48 hours. b@example.net: mx.example.net: the server did not answer in time.", "Nach 48 Stunden aufgegeben. b@example.net: mx.example.net: Der Server hat nicht rechtzeitig geantwortet.")]
    [InlineData("SMTP: '10.0.0.7' may not send as a@example.org (10.0.0.7). (4 more like this since the last entry)", "10.0.0.7 darf nicht als a@example.org senden (10.0.0.7). (4 weitere dieser Art)")]
    [InlineData("The share could not open the folder: the share is full.", "Die Freigabe meldet: die Freigabe ist voll.")]
    public void A_stored_sentence_is_shown_in_the_language_of_the_page(string stored, string expected)
        => Assert.Equal(expected, LogTexts.Show(stored, German));

    [Fact]
    public void Quotes_brackets_and_braces_in_a_value_stay_what_they_are()
    {
        Assert.Equal("O'Brien 'the {0}' (x) hat sich angemeldet.", LogTexts.Show("'O'Brien 'the {0}' (x)' signed in.", German));
        Assert.Equal("Das Postfach „A' was {1} (deleted).“ wurde gelöscht.", LogTexts.Show("The mailbox 'A' was {1} (deleted).' was deleted.", German));
        Assert.Equal("„Sale: 50 %, only {today}“ von a@example.org konnte nicht an b@example.net zugestellt werden.",
            LogTexts.Show("'Sale: 50 %, only {today}' from a@example.org could not be delivered to b@example.net.", German));
    }

    [Theory]
    [InlineData("550 5.1.1 <b@example.net>: Recipient address rejected; see (https://example.net/{id}), code: 7")]
    [InlineData("a line from long ago, which nothing writes any more: '{0}'")]
    [InlineData("(")]
    [InlineData("; , : ")]
    public void What_the_list_does_not_know_is_shown_as_it_is(string stored)
    {
        Assert.Equal(stored, LogTexts.Show(stored, German));
        Assert.Null(LogTexts.Answer(stored));
    }

    [Fact]
    public void Nothing_stored_is_nothing_shown()
    {
        Assert.Equal(string.Empty, LogTexts.Show(null, German));
        Assert.Null(LogTexts.Answer(null));
    }

    [Fact]
    public void The_technical_reason_is_left_out_and_given_apart()
    {
        Assert.Equal("No such host is known.", LogTexts.Answer("Strato: imap.example.org: cannot connect (No such host is known.). (2 new messages)"));
        Assert.Equal("connection refused", LogTexts.Answer("Not compared: No connection to dc.example.org:389: connection refused"));
        Assert.Null(LogTexts.Answer("'peter' signed in."));
    }

    [Fact]
    public void Each_line_of_a_failed_delivery_is_a_sentence_of_its_own()
        => Assert.Equal(
            "a@example.net: Die Adresse des Empfängers ist ungültig.\nb@example.net: mx.example.net ist nicht erreichbar.",
            LogTexts.Show("a@example.net: The recipient address is not valid.\nb@example.net: mx.example.net: cannot connect (refused).", German));

    /// <summary>An answer of a foreign server can be long and full of separators: a page must not wait for it.</summary>
    [Fact]
    public void A_long_answer_costs_no_time()
    {
        string stored = string.Concat(Enumerable.Repeat("a: b (c), d; ", 5000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(stored, LogTexts.Show(stored, German));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    // ---- reading the source ----

    /// <summary>Calls that write a line of the activity log: <c>_log.InfoAsync(</c>, <c>_context.Activity.WarnAsync(</c>, the private <c>LogAsync(</c> of a service.</summary>
    [GeneratedRegex(@"(?<!Task )(?<on>\.)?\b(?:Info|Warn|Error|Log)Async\(")]
    private static partial Regex LogCall();

    /// <summary>Where a reason is made that ends up in LastSyncMessage, LastCheckMessage, LastError or the history of the backups.</summary>
    [GeneratedRegex(@"new (?:SyncConfiguration|BackupStorage|BackupCorrupt|BackupIncompatible|BackupPassphrase|Directory)Exception\(|new (?:MxLookup|RecipientOutcome|StorageCheck)\(|\.RecordRest\(|\bFolderErrors\.Add\(|\brun\.Note\(")]
    private static partial Regex StoredReason();

    [GeneratedRegex(@":(?:text|answer)\}")]
    private static partial Regex Kind();

    [GeneratedRegex(@"\{(\d)")]
    private static partial Regex Number();

    [GeneratedRegex(@"\u0001[^\u0002]*\u0002")]
    private static partial Regex Hole();

    [GeneratedRegex(@"[A-Za-z]{2,}")]
    private static partial Regex Word();

    private static List<int> Numbers(string text) => Number().Matches(text).Select(m => m.Groups[1].Value[0] - '0').Distinct().Order().ToList();

    /// <summary>A key like "listen:25" is none, and "{0}: {1}" only puts two others together.</summary>
    private static bool IsSentence(string literal)
    {
        string text = Hole().Replace(literal, string.Empty);
        return text.Contains(' ') && Word().Count(text) > 1;
    }

    /// <summary>What stands in a hole of a sentence, when that is a piece of the sentence and not a value.</summary>
    private static readonly Dictionary<string, string[]> Pieces = new(StringComparer.Ordinal)
    {
        ["how"] = ["", " through MatIdentity"],
        ["what"] = ["signed out", "signed out everywhere", "left the tenant", "was removed from the tenant"],
        ["why"] = ["", " within 48 hours", "there is no company for a@example.org"],
        ["bounce"] = ["", " A bounce was delivered to the sender."],
        ["(user.IsActive ? \"on\" : \"off\")"] = ["on", "off"],
        ["mode"] = Enum.GetNames<TwoFactorMode>(),
    };

    private static IEnumerable<string> Samples(string literal)
    {
        IEnumerable<string> sentences = [string.Empty];
        foreach (string piece in literal.Split('\u0002'))
        {
            string[] parts = piece.Split('\u0001');
            string[] values = parts.Length == 1 ? [parts[0]] : (Pieces.GetValueOrDefault(parts[1]) ?? ["w"]).Select(v => parts[0] + v).ToArray();
            sentences = sentences.SelectMany(s => values.Select(v => s + v)).ToList();
        }

        // Not every piece belongs to every sentence ("MatIdentity: 'x' left the tenant"): one that fits is enough.
        List<string> all = sentences.Distinct().ToList();
        return all.Exists(LogTexts.Knows) ? all.Where(LogTexts.Knows) : all;
    }

    private static IEnumerable<(string File, string Code)> SourceFiles()
        => Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(Source, file).Replace('\\', '/'))
            .Where(file => !file.StartsWith("bin/", StringComparison.Ordinal) && !file.StartsWith("obj/", StringComparison.Ordinal) && !file.StartsWith("Migrations/", StringComparison.Ordinal))
            .Where(file => file is not ("Services/LogTexts.cs" or "Services/ActivityLogger.cs" or "MailServer/Smtp/SmtpActivityLog.cs" or "MailSync/MailSyncRunner.cs"))   // they pass on what others wrote
            .Select(file => (file, File.ReadAllText(Path.Combine(Source, file))));

    /// <summary>The arguments of a call, from behind its opening bracket.</summary>
    private static List<string> Arguments(string code, int from)
    {
        var arguments = new List<string>();
        int depth = 0, start = from;
        for (int i = from; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '"':
                    i = EndOfLiteral(code, i) - 1;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}' when depth-- == 0:
                    arguments.Add(code[start..i]);
                    return arguments;
                case ',' when depth == 0:
                    arguments.Add(code[start..i]);
                    start = i + 1;
                    break;
            }
        }

        return arguments;
    }

    /// <summary>
    /// The string literals in a piece of code. A hole of an interpolated one is written as U+0001, its expression, U+0002; two literals added up are one.
    /// </summary>
    private static List<string> Literals(string code)
    {
        var found = new List<string>();
        int end = -1;
        for (int i = 0; i < code.Length; i++)
        {
            if (code[i] == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                i = code.IndexOf('\n', i) is int line and >= 0 ? line : code.Length;
                continue;
            }

            if (code[i] == '\'' && i + 2 < code.Length)
            {
                i = code.IndexOf('\'', code[i + 1] == '\\' ? i + 3 : i + 2) is int quote and >= 0 && quote - i < 9 ? quote : i;
                continue;
            }

            if (code[i] != '"')
            {
                continue;
            }

            int next = EndOfLiteral(code, i);
            string literal = Read(code[(i + 1)..(next - 1)], i > 0 && code[i - 1] == '$');
            bool goesOn = end >= 0 && code[end..i].Trim() is "+" or "+ $";
            if (goesOn)
            {
                found[^1] += literal;
            }
            else
            {
                found.Add(literal);
            }

            end = next;
            i = next - 1;
        }

        return found;
    }

    private static string Read(string literal, bool interpolated)
    {
        var text = new StringBuilder();
        for (int i = 0; i < literal.Length; i++)
        {
            if (literal[i] == '\\')
            {
                text.Append(literal[++i]);
            }
            else if (interpolated && literal[i] == '{')
            {
                int close = EndOfHole(literal, i);
                text.Append('\u0001').Append(literal[(i + 1)..(close - 1)]).Append('\u0002');
                i = close - 1;
            }
            else
            {
                text.Append(literal[i]);
            }
        }

        return text.ToString();
    }

    /// <summary>The position behind a literal that starts with its quote at <paramref name="at"/>; a hole of it can have literals of its own.</summary>
    private static int EndOfLiteral(string code, int at)
    {
        bool interpolated = at > 0 && code[at - 1] == '$';
        for (int i = at + 1; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '\\':
                    i++;
                    break;
                case '{' when interpolated:
                    i = EndOfHole(code, i) - 1;
                    break;
                case '"':
                    return i + 1;
            }
        }

        return code.Length;
    }

    private static int EndOfHole(string code, int at)
    {
        int depth = 0;
        for (int i = at; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '"':
                    i = EndOfLiteral(code, i) - 1;
                    break;
                case '{':
                    depth++;
                    break;
                case '}' when --depth == 0:
                    return i + 1;
            }
        }

        return code.Length;
    }

    private static string FindSource()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MatMail.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The repository root was not found.");
        }

        return Path.Combine(root, "src", "MatMail");
    }

    private static Dictionary<string, string> ReadGerman()
        => XDocument.Load(Path.Combine(Source, "Resources", "SharedResource.de.resx")).Root!.Elements("data")
            .ToDictionary(d => d.Attribute("name")!.Value, d => d.Element("value")!.Value, StringComparer.Ordinal);

    private sealed class Resource(Dictionary<string, string> texts) : IStringLocalizer
    {
        public LocalizedString this[string name] => new(name, texts.GetValueOrDefault(name, name), !texts.ContainsKey(name));

        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(this[name].Value, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }
}
