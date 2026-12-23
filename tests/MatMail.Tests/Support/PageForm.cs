using System.Net;
using System.Text.RegularExpressions;

namespace MatMail.Tests.Support;

/// <summary>
/// A form as a browser sends it: every field of the page with what stands in it (hidden ones too, a box only when it is ticked, nothing that is
/// disabled), changed where the test types something. What a page takes along from one step to the next is part of what is tested.
/// </summary>
internal sealed partial class PageForm
{
    private readonly List<KeyValuePair<string, string>> _fields = [];
    private readonly string _action;

    /// <param name="html">The page.</param>
    /// <param name="holds">A text that only the form in question has.</param>
    /// <param name="page">The address of the page: a form without one of its own goes there.</param>
    public PageForm(string html, string holds = "class=\"mat-form", string? page = null)
    {
        string form = FormRegex().Matches(html).Select(m => m.Value).FirstOrDefault(f => f.Contains(holds, StringComparison.Ordinal))
                      ?? throw new InvalidOperationException($"No form with {holds}");
        _action = Attribute(form[..form.IndexOf('>')], "action") ?? page ?? throw new InvalidOperationException("The form has no address");
        foreach (string input in InputRegex().Matches(form).Select(m => m.Value))
        {
            bool sent = Attribute(input, "type") is not ("checkbox" or "radio") || Has(input, "checked");
            if (sent && !Has(input, "disabled") && Attribute(input, "name") is { } name)
            {
                _fields.Add(new(name, Attribute(input, "value") ?? (Attribute(input, "type") == "checkbox" ? "on" : string.Empty)));
            }
        }

        foreach (Match area in AreaRegex().Matches(form))
        {
            _fields.Add(new(Attribute(area.Groups[1].Value, "name")!, WebUtility.HtmlDecode(area.Groups[2].Value).TrimStart('\r', '\n')));
        }

        // Every chosen option; a list that is no multiple choice sends its first one when none is marked.
        foreach (Match list in SelectRegex().Matches(form))
        {
            List<string> options = OptionRegex().Matches(list.Groups[2].Value).Select(m => m.Value).ToList();
            List<string> chosen = options.Where(o => Has(o, "selected")).ToList();
            foreach (string option in chosen.Count > 0 || Has(list.Groups[1].Value, "multiple") ? chosen : options.Take(1))
            {
                _fields.Add(new(Attribute(list.Groups[1].Value, "name")!, Attribute(option, "value") ?? string.Empty));
            }
        }
    }

    /// <summary>What the browser sends with it.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields => _fields;

    public string? this[string name] => _fields.Where(f => f.Key == name).Select(f => f.Value).FirstOrDefault();

    /// <summary>Types something, ticks a box ("true") or chooses; null: takes it away.</summary>
    public PageForm With(string name, string? value)
    {
        _fields.RemoveAll(f => f.Key == name);
        if (value is not null)
        {
            _fields.Add(new(name, value));
        }

        return this;
    }

    public PageForm With(string name, long value) => With(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <param name="handler">The button that was pressed; null: the first one.</param>
    public Task<HttpResponseMessage> SendAsync(HttpClient browser, string? handler = null)
    {
        string target = handler is null ? _action : _action + (_action.Contains('?') ? '&' : '?') + "handler=" + handler;
        return browser.PostAsync(target, new FormUrlEncodedContent(_fields));
    }

    private static string? Attribute(string tag, string name) => Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;

    private static bool Has(string tag, string name) => Regex.IsMatch(tag, $"\\s{name}(=|\\s|/|>)");

    [GeneratedRegex("<form\\b.*?</form>", RegexOptions.Singleline)]
    private static partial Regex FormRegex();

    [GeneratedRegex("<input\\b[^>]*>")]
    private static partial Regex InputRegex();

    [GeneratedRegex("<select\\b([^>]*\\sname=[^>]*)>(.*?)</select>", RegexOptions.Singleline)]
    private static partial Regex SelectRegex();

    [GeneratedRegex("<option\\b[^>]*>")]
    private static partial Regex OptionRegex();

    [GeneratedRegex("<textarea\\b([^>]*)>(.*?)</textarea>", RegexOptions.Singleline)]
    private static partial Regex AreaRegex();
}
