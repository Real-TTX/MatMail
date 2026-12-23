using System.Text.RegularExpressions;
using MatMail.Tests.Support;

namespace MatMail.Tests;

/// <summary>The own classes (mm-*) and the style sheets belong together: a rule nobody uses goes, and a class a page names has its rule.</summary>
public partial class StyleSheetTests
{
    /// <summary>Found by a script, without a look of its own.</summary>
    private static readonly string[] ForScripts = ["mm-sync-label"];

    private static readonly string Source = string.Concat(Files("*.cshtml").Concat(Files("*.cs")).Concat(Files("*.js")).Select(File.ReadAllText));

    [Fact]
    public void Every_rule_of_the_pages_is_used()
        => Assert.Equal([], ClassesOf("matmail.css").Where(name => !Regex.IsMatch(Source, $@"(?<![\w-]){name}(?![\w-])")));

    [Fact]
    public void Every_class_a_page_names_has_a_rule()
    {
        var known = new HashSet<string>([.. ClassesOf("matmail.css"), .. ClassesOf("mail.css"), .. ForScripts]);
        List<string> named = Files("*.cshtml").SelectMany(file => ClassAttribute().Matches(File.ReadAllText(file))).SelectMany(m => OwnClass().Matches(m.Value)).Select(m => m.Value).Distinct().ToList();
        Assert.True(named.Count > 30, "the pages were not read");
        Assert.Equal([], named.Where(name => !known.Contains(name)));
    }

    private static IEnumerable<string> ClassesOf(string sheet)
        => ClassSelector().Matches(Comment().Replace(File.ReadAllText(Path.Combine(AppSource.Folder, "wwwroot", "css", sheet)), string.Empty)).Select(m => m.Groups[1].Value).Distinct();

    private static IEnumerable<string> Files(string pattern)
        => Directory.EnumerateFiles(AppSource.Folder, pattern, SearchOption.AllDirectories).Where(file => !BuildFolder().IsMatch(file));

    [GeneratedRegex("""\bclass="[^"]*(?:@\([^)]*\)[^"]*)*["]""")]
    private static partial Regex ClassAttribute();

    [GeneratedRegex(@"(?<![\w-])mm-[a-z][\w-]*")]
    private static partial Regex OwnClass();

    [GeneratedRegex(@"\.(mm-[a-z][\w-]*)")]
    private static partial Regex ClassSelector();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"[\\/](bin|obj)[\\/]")]
    private static partial Regex BuildFolder();
}
