using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LightShow.App.Tests;

/// <summary>The rules for text on the screens, checked on the views' source: explanations are help markers, not
/// paragraphs, and units stand beside values, not in labels.</summary>
public sealed class TextTests
{
    private static string Here([CallerFilePath] string path = "") => path;

    private static readonly string App = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "LightShow.App"));

    private static IEnumerable<(string File, XElement Element)> Elements() =>
        from file in Directory.EnumerateFiles(App, "*.axaml", SearchOption.AllDirectories)
        let relative = Path.GetRelativePath(App, file)
        where !relative.StartsWith("bin") && !relative.StartsWith("obj")
        from element in XDocument.Load(file, LoadOptions.SetLineInfo).Descendants()
        select (relative, element);

    private static string? Literal(XElement element, string name) =>
        element.Attribute(name)?.Value is { } text && !text.StartsWith('{') ? text : null;

    private static string Where((string File, XElement Element) e) =>
        $"{e.File}:{((System.Xml.IXmlLineInfo)e.Element).LineNumber} {e.Element.Name.LocalName}";

    [Fact]
    public void No_screen_shows_a_long_paragraph()
    {
        var views = Elements().ToList();
        Assert.Contains(views, e => e.File.EndsWith("MainView.axaml"));
        var long_ = from e in views
            where e.Element.Name.LocalName == "TextBlock" && Literal(e.Element, "Text") is { Length: > 120 }
            where !InWarning(e.Element)
            select Where(e);
        Assert.Empty(long_); // an explanation is a c:Help; only a safety warning (Border.warning) stays in view
    }

    private static bool InWarning(XElement element) =>
        element.Ancestors().Any(a => a.Name.LocalName == "Border" && (a.Attribute("Classes")?.Value.Split(' ').Contains("warning") ?? false));

    [Fact]
    public void A_warning_is_short()
    {
        var warnings = Elements().Where(e => e.Element.Name.LocalName == "TextBlock" && InWarning(e.Element) && Literal(e.Element, "Text") != null).ToList();
        Assert.True(warnings.Count >= 3, "The warnings were not found."); // flicker, delete all movies, scan flashes
        Assert.Empty(warnings.Where(e => Literal(e.Element, "Text")!.Length > 120).Select(Where));
    }

    [Fact]
    public void Labels_carry_no_units_in_brackets()
    {
        var units = new Regex(@"\((m|s|ms|seconds)\)");
        var labelled = from e in Elements()
            from name in (string[])["Text", "Content"]
            where e.Element.Name.LocalName != "Help" && Literal(e.Element, name) is { } text && units.IsMatch(text)
            select Where(e);
        Assert.Empty(labelled); // the unit stands beside the value (TextBlock.unit)
    }
}
