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

    [Fact]
    public void Halting_buttons_say_stop_and_show_only_while_running()
    {
        var halting = (from e in Elements()
            where e.Element.Name.LocalName == "Button"
            let command = e.Element.Attribute("Command")?.Value ?? ""
            where Regex.IsMatch(command, @"(Cancel\w*Command|StopPlacingCommand)\}$")
            where !(e.File.EndsWith("SetupWizardView.axaml") && command == "{Binding CancelCommand}") // the wizard's own Cancel leaves it
            select e).ToList();
        Assert.True(halting.Count >= 9, "The halting buttons were not found.");
        Assert.Empty(halting.Where(e => !(Literal(e.Element, "Content")?.StartsWith("Stop ") ?? false)).Select(Where));
        Assert.Empty(halting.Where(e => e.Element.Attribute("IsVisible") == null).Select(Where)); // no disabled grey button
    }

    [Fact]
    public void The_views_say_each_thing_one_way()
    {
        var texts = Elements().SelectMany(e => new[] { "Text", "Content", "PlaceholderText" }.Select(n => Literal(e.Element, n))).OfType<string>().ToHashSet();
        string[] gone = ["Capture stop", "Remove last stop", "Unsaved stops", "Real lights", "Place copy", "Edit group", "Edit design…", "Group the selected clips",
            "Preview a group", "Preview a device group", "Saved in", "− Clips", "Groups", "Group name", "Keep", "Percent", "Remove this effect from the show.", "Stop fixing", "Fix automatically"];
        string[] there = ["Capture this view", "Stop capture", "Stop camera", "Stop search", "Stop filling", "Stop placing", "Stop check", "Stop baking", "Stop copying",
            "Stop loading", "Delete effect…", "Delete the effect", "Edit effect…", "Clip groups", "Delete preset", "Keep it", "Delete it", "Continue setup", "Meters",
            "Percent of the installation", "Preview a clip group", "Name in formulas", "Unit", "On the real lights", "Delete the effect", "Place a copy at playhead", "Edit clip group", "Show scanned lights"];
        Assert.Equal("", string.Join(", ", gone.Where(texts.Contains)));
        Assert.Equal("", string.Join(", ", there.Where(t => !texts.Contains(t))));
        Assert.Contains(Elements(), e => Literal(e.Element, "Content") == "Delete the effect" && e.Element.Attribute("IsEnabled")?.Value == "{Binding Effects.IsDesignUnused}"); // off while clips or layers use it
        Assert.Empty(Elements().Where(e => e.Element.Attribute("Foreground")?.Value == "OrangeRed" && !e.File.EndsWith("App.axaml")).Select(Where)); // a class in App.axaml
        Assert.Contains(Elements(), e => e.File.EndsWith("SetupWizardView.axaml") && Literal(e.Element, "Content") == "Next" && e.Element.Attribute("IsDefault")?.Value == "True");
    }

    [Fact]
    public void Scan_texts_call_a_camera_position_a_view()
    {
        var stop = new Regex(@"\b[Ss]tops?\b");
        var found = new List<string>();
        foreach (string file in new[] { "ScanViewModel.cs", "StopCaptureService.cs", "ProjectPackage.cs" })
            foreach (string line in File.ReadLines(Path.Combine(App, "Pages", file)))
                foreach (Match m in Regex.Matches(line, "\"(?:[^\"\\\\]|\\\\.)*\"|//.*$"))
                {
                    if (m.Value.StartsWith("//")) break; // a comment ends the line
                    if (stop.IsMatch(Regex.Replace(m.Value, @"\{[^}]*\}", "").Replace("Stop capture", "").Replace(".stops", ""))) found.Add($"{file}: {m.Value}"); // not the code in a {hole}
                }
        foreach (var e in Elements().Where(e => e.File.EndsWith("ScanView.axaml")))
            foreach (string name in (string[])["Text", "Content"])
                if (Literal(e.Element, name) is { } text && stop.IsMatch(text.Replace("Stop capture", "").Replace("Stop camera", ""))) found.Add($"{Where(e)}: {text}");
        Assert.Empty(found);
    }

    [Fact]
    public void Guide_uses_the_current_labels()
    {
        string docs = Path.GetFullPath(Path.Combine(App, "..", "..", "docs"));
        string[] old = ["Capture stop", "Remove last stop", "Unsaved stops", "2 Correct", "Step 2: Correct", "Real lights off", "Place copy", "Edit group",
            "Preview a group", "Preview a device group", "Edit design", "Designing '", "Saved in", "Keep** (", "fw ",
            "− Clips", "Group the selected clips", "Edit design…", "Interpolated", "prio "];
        foreach (string file in new[] { "USER-GUIDE.md", "QUICKSTART.md" })
        {
            string text = File.ReadAllText(Path.Combine(docs, file));
            Assert.Equal("", string.Join(", ", old.Where(text.Contains).Select(o => $"{file}: {o}")));
            Assert.Contains("Turn off", text);
        }
    }
}
