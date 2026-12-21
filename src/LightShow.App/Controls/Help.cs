using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace LightShow.App.Controls;

/// <summary>The "?" beside a field or heading: its <see cref="Text"/> shows as a tooltip, on hover and on a click or
/// tap (touch has no hover). <c>**bold**</c> marks bold words, a line break starts a new line.</summary>
public sealed class Help : Button
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Help, string?>(nameof(Text));

    public Help()
    {
        Content = "?";
        Classes.Add("help"); // the look: App.axaml
        AutomationProperties.SetName(this, "Help");
    }

    protected override Type StyleKeyOverride => typeof(Button);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TextProperty) return;
        TextBlock? tip = null;
        if (Text is { Length: > 0 } text)
        {
            tip = new TextBlock { MaxWidth = 320, TextWrapping = TextWrapping.Wrap };
            tip.Inlines!.AddRange(Parse(text));
        }
        ToolTip.SetTip(this, tip);
        AutomationProperties.SetHelpText(this, Text?.Replace("**", ""));
    }

    protected override void OnClick()
    {
        base.OnClick();
        ToolTip.SetIsOpen(this, !ToolTip.GetIsOpen(this));
    }

    /// <summary>The text as runs: every second part between <c>**</c> is bold, a line break in the text is one in the result.</summary>
    public static IReadOnlyList<Inline> Parse(string text)
    {
        var inlines = new List<Inline>();
        string[] parts = text.Split("**");
        for (int i = 0; i < parts.Length; i++)
        {
            string[] lines = parts[i].ReplaceLineEndings("\n").Split('\n');
            for (int k = 0; k < lines.Length; k++)
            {
                if (k > 0) inlines.Add(new LineBreak());
                if (lines[k].Length == 0) continue;
                var run = new Run(lines[k]);
                if (i % 2 == 1) run.FontWeight = FontWeight.Bold;
                inlines.Add(run);
            }
        }
        return inlines;
    }
}
