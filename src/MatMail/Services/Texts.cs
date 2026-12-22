namespace MatMail.Services;

/// <summary>Texts that reach a page on a detour, so that <c>tools/i18n.mjs</c> would not see that they are used.</summary>
public static class Texts
{
    /// <summary>
    /// Marks an English text as a localization key and returns it as it is. For a key that a page gets any other way than through its localizer or
    /// a <c>Failure</c>: the refusal of a service, a sentence with placeholders in a table. Without the mark its German text counts as unused.
    /// </summary>
    public static string TextKey(string key) => key;
}
