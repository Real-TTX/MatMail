using System.Xml.Linq;

namespace MatMail.Tests.Support;

/// <summary>The source of the application: some rules (a text for every sentence, no database in a page) can only be read there.</summary>
internal static class AppSource
{
    /// <summary>The folder src/MatMail.</summary>
    public static readonly string Folder = Find();

    /// <summary>The German texts by their English keys.</summary>
    public static Dictionary<string, string> German()
        => XDocument.Load(Path.Combine(Folder, "Resources", "SharedResource.de.resx")).Root!.Elements("data")
            .ToDictionary(d => d.Attribute("name")!.Value, d => d.Element("value")!.Value, StringComparer.Ordinal);

    private static string Find()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "MatMail.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The repository root was not found.");
        }

        return Path.Combine(root, "src", "MatMail");
    }
}
