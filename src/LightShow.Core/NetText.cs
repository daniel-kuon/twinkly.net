using System.Globalization;
using System.Text;

namespace LightShow.Core;

/// <summary>Text that came from the network (a device's name, its firmware version), made safe to show.</summary>
public static class NetText
{
    /// <summary>The text on one line of at most <paramref name="max"/> characters. What does not print becomes a
    /// space: control characters, format characters (the ones that turn the reading direction, zero-width ones) and
    /// line and paragraph separators. It is cut between text elements, never inside a surrogate pair or between a
    /// letter and its accent.</summary>
    /// <param name="cut">Put at the end of a text that was cut, e.g. "…"; it counts towards <paramref name="max"/>.</param>
    public static string OneLine(string? text, int max, string cut = "")
    {
        var clean = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes()) // half a surrogate pair comes out as U+FFFD
            clean.Append(Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? " " : rune.ToString());
        string line = clean.ToString();
        if (line.Length <= max) return line;

        int room = Math.Max(0, max - cut.Length), length = 0;
        var elements = StringInfo.GetTextElementEnumerator(line);
        while (elements.MoveNext() && elements.ElementIndex + elements.GetTextElement().Length <= room)
            length = elements.ElementIndex + elements.GetTextElement().Length;
        return line[..length] + cut;
    }
}
