using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LightShow.App.Controls;

/// <summary>The "?" beside a field or heading: its <see cref="Text"/> shows as a tooltip, on hover and on a click or
/// tap (touch has no hover). Opened by a click it stays until a press elsewhere or until the focus moves on.
/// <c>**bold**</c> marks bold words, a line break starts a new line.</summary>
public sealed class Help : Button
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<Help, string?>(nameof(Text));

    private TopLevel? _pinnedIn; // set while a click keeps the tooltip open: where presses elsewhere are watched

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
        // The tooltip service closes a tooltip on every press and when the pointer (or the finger) leaves. One that a
        // click opened comes back; posted, because the service is in the middle of closing it.
        if (change.Property == ToolTip.IsOpenProperty && _pinnedIn != null && !change.GetNewValue<bool>())
            Dispatcher.UIThread.Post(() =>
            {
                if (_pinnedIn != null) ToolTip.SetIsOpen(this, true);
            });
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

    /// <summary>Opens the tooltip and keeps it open; a second click changes nothing.</summary>
    protected override void OnClick()
    {
        base.OnClick();
        if (_pinnedIn == null && TopLevel.GetTopLevel(this) is { } top)
        {
            _pinnedIn = top;
            top.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        }
        ToolTip.SetIsOpen(this, true);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual pressed && (pressed == this || this.IsVisualAncestorOf(pressed))) return; // the click that follows keeps it open
        Unpin();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        Unpin();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Unpin();
    }

    private void Unpin()
    {
        if (_pinnedIn is not { } top) return;
        _pinnedIn = null;
        top.RemoveHandler(PointerPressedEvent, OnPressed);
        ToolTip.SetIsOpen(this, false);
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
