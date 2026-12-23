using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>The box formulas are typed in: colored names and the list of names to pick from.</summary>
public sealed class ExpressionBoxTests : IAsyncDisposable
{
    private const int Leds = 8;

    private sealed class SilentPlayer : IAudioPlayer
    {
        public double PositionSeconds { get; set; }
        public double DurationSeconds => 10;
        public double Volume { get; set; } = 1;
        public bool IsPlaying { get; set; }
        public string? OutputDeviceName => "Speakers";
        public event Action? DeviceChanged { add { } remove { } }
        public void Load(Stream audio, bool loop = false) => audio.Dispose();
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Seek(double seconds) => PositionSeconds = seconds;
        public (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default) => (new float[22050], 22050);
        public void Dispose() { }
    }

    private sealed class Holder
    {
        public string Text { get; set; } = "";
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-expression-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly SilentPlayer _player = new();
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;
    private readonly ShowDocument _doc;
    private readonly ShowViewModel _show;

    public ExpressionBoxTests()
    {
        _ws = Workspace.Open(_root);
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        for (int i = 0; i < Leds; i++) inst.Leds[i].Position = new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4);
        _ws.SaveInstallation("a", inst);
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
        _doc = new ShowDocument(_ws, _time, a => a());
        var music = new MusicViewModel(_ws, _settings, _player, new CalibrationViewModel(_ws, _settings, _player, _engine, a => a()), a => a());
        var effects = new EffectTestViewModel(_ws, _settings, _engine, _time, a => a(), _doc);
        var timeline = new TimelineViewModel(_ws, _settings, _engine, music, _player, null, _time, a => a(), _doc);
        _show = new ShowViewModel(effects, timeline, music, _engine);
    }

    // Awaited, not blocked on: switching the lights off comes back to the UI thread this runs on.
    public async ValueTask DisposeAsync()
    {
        await _show.LeaveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await _engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await _doc.Writing.WaitAsync(TimeSpan.FromSeconds(10));
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for: " + what);
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }

    private static EffectInfo Info(string type) => EffectRegistry.All.First(e => e.TypeName == type);

    /// <summary>A focused box for per-LED formulas, alone in a window.</summary>
    private static (Window Window, ExpressionBox Box) Open(string text = "")
    {
        var box = new ExpressionBox { Catalog = ExpressionCatalog.PerLed, Text = text };
        var window = new Window { Width = 500, Height = 400, Content = new StackPanel { Children = { box, new Button { Content = "Other" } } } };
        window.Show();
        Assert.True(box.Focus());
        box.CaretIndex = text.Length;
        Dispatcher.UIThread.RunJobs();
        return (window, box);
    }

    /// <summary>Types, and lets the box look at what it got (it does so once the edit is through).</summary>
    private static void Type(Window window, string text)
    {
        window.KeyTextInput(text);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Shown(Control content)
    {
        var window = new Window { Width = 420, Height = 700, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static Visual PopupContent(ExpressionBox box) => box.GetVisualDescendants().OfType<Popup>().Single().Child!;

    private static List<string?> PopupTexts(ExpressionBox box)
    {
        Dispatcher.UIThread.RunJobs();
        return [.. PopupContent(box).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)];
    }

    /// <summary>The runs of the text as it is drawn: from, to, how.</summary>
    private static List<(int Start, int End, TextRunProperties? Look)> Runs(ExpressionBox box)
    {
        Dispatcher.UIThread.RunJobs();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().Single();
        Assert.IsType<ExpressionPresenter>(presenter);
        var runs = new List<(int, int, TextRunProperties?)>();
        int at = 0;
        foreach (var run in presenter.TextLayout.TextLines.SelectMany(l => l.TextRuns))
        {
            runs.Add((at, at + run.Length, run.Properties));
            at += run.Length;
        }
        return runs;
    }

    private static Color Brush(Control at, string key)
    {
        Assert.True(at.TryFindResource(key, at.ActualThemeVariant, out object? brush), key);
        return Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    }

    private static Color? ColorOf(TextRunProperties? look) => (look?.ForegroundBrush as ISolidColorBrush)?.Color;

    [AvaloniaFact]
    public void Typing_a_name_opens_matching_completions()
    {
        var (window, box) = Open();
        Assert.False(box.IsCompletionOpen);
        Type(window, "s");
        Assert.True(box.IsCompletionOpen);
        Assert.Equal("sin", box.Completions[0].Name);
        Assert.Equal("sin", box.SelectedCompletion?.Name);
        Type(window, "q");
        Assert.Equal(["sqrt"], box.Completions.Select(n => n.Name));
        // The whole name is there and nothing else starts with it: nothing left to offer.
        Type(window, "rt");
        Assert.False(box.IsCompletionOpen);
        Assert.Empty(box.Completions);
        // A number or an operator is no name.
        Type(window, " + 2");
        Assert.False(box.IsCompletionOpen);
        // Taking a letter away looks again.
        Type(window, " + si");
        Assert.Equal(["sin"], box.Completions.Select(n => n.Name));
        Press(window, PhysicalKey.Backspace);
        Assert.Equal("sqrt + 2 + s", box.Text);
        Assert.Equal(["sin", "sqrt", "step", "smoothstep"], box.Completions.Select(n => n.Name));
        window.Close();
    }

    [AvaloniaFact]
    public void Ctrl_space_lists_every_name_with_its_description()
    {
        var (window, box) = Open();
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Assert.True(box.IsCompletionOpen);
        Assert.Equal(ExpressionCatalog.PerLed.Names.Count, box.Completions.Count);
        Assert.Equal("x", box.SelectedCompletion?.Name);
        Assert.Equal("", box.Text ?? "");
        var texts = PopupTexts(box);
        Assert.Contains(texts, s => s == "Position across, 0..1 of the bounding box");
        Assert.Contains(texts, s => s == "x");
        // The space the keyboard may send with it is not typed; the next one is, and with no name at the caret the list goes.
        Type(window, " ");
        Assert.Equal("", box.Text ?? "");
        Assert.True(box.IsCompletionOpen);
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Type(window, " ");
        Assert.Equal(" ", box.Text);
        Assert.False(box.IsCompletionOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Ctrl_space_on_a_word_picks_the_first_name_that_starts_with_it()
    {
        var (window, box) = Open("sin(t) * sm");
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Assert.Equal(ExpressionCatalog.PerLed.Names.Count, box.Completions.Count);
        Assert.Equal("smoothstep", box.SelectedCompletion?.Name);
        Assert.Contains(PopupTexts(box), s => s == "smoothstep(e0, e1, x)"); // scrolled to
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Equal("sin(t) * smoothstep(", box.Text);
        Assert.True(box.IsFocused); // Tab went to the list, not to the next control
        // A null catalogue is that of formula parameters: no per-LED variables.
        box.Catalog = null;
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Assert.Equal(ExpressionCatalog.Formula.Names.Select(n => n.Name), box.Completions.Select(n => n.Name));
        window.Close();
    }

    [AvaloniaFact]
    public void Enter_or_tab_accepts_and_escape_closes()
    {
        var (window, box) = Open();
        Type(window, "sm");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(("smoothstep(", 11), (box.Text, box.CaretIndex));
        Assert.False(box.IsCompletionOpen);
        Type(window, "b");                           // opens: b, bass, beat
        Assert.Equal(["b", "bass", "beat"], box.Completions.Select(n => n.Name));
        bool? handled = null;
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => handled = e.Handled, RoutingStrategies.Bubble, true);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.False(box.IsCompletionOpen);
        Assert.Equal("smoothstep(b", box.Text);
        Assert.True(handled); // the key was the list's
        window.Close();
    }

    [AvaloniaFact]
    public void Arrows_move_through_the_list()
    {
        var (window, box) = Open();
        Type(window, "s");
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Equal("sqrt", box.SelectedCompletion?.Name);
        Assert.Equal(1, box.CaretIndex);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None); // stays on the first
        Assert.Equal("sin", box.SelectedCompletion?.Name);
        for (int i = 0; i < 9; i++) window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); // stays on the last
        Assert.Equal("smoothstep", box.SelectedCompletion?.Name);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Equal("sqrt(", box.Text);
        Assert.False(box.IsCompletionOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Tapping_a_name_accepts_it()
    {
        var (window, box) = Open();
        Type(window, "s");
        Dispatcher.UIThread.RunJobs();
        var row = PopupContent(box).GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.DataContext is ExpressionName { Name: "step" });
        var top = TopLevel.GetTopLevel(row)!;
        var point = row.TranslatePoint(new Point(8, 8), top)!.Value;
        top.MouseDown(point, MouseButton.Left);
        top.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(("step(", 5), (box.Text, box.CaretIndex));
        Assert.False(box.IsCompletionOpen);
        Assert.True(box.IsFocused); // typing goes on
        window.Close();
    }

    [AvaloniaFact]
    public void The_list_closes_when_the_focus_leaves_or_the_caret_walks_off()
    {
        var (window, box) = Open();
        Type(window, "s");
        Assert.True(box.IsCompletionOpen);
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Other").Focus();
        Assert.False(box.IsCompletionOpen);

        box.Focus();
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Assert.True(box.IsCompletionOpen);
        window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None); // no name left of the caret now
        Assert.Equal(0, box.CaretIndex);
        Assert.False(box.IsCompletionOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Keys_work_as_usual_while_no_completion_is_open()
    {
        var (window, box) = Open("1 + 2");
        Assert.False(box.IsCompletionOpen);
        bool? handled = null;
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => handled = e.Handled, RoutingStrategies.Bubble, true);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal("1 + 2", box.Text);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.False(handled);
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Assert.Equal(4, box.CaretIndex);
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.False(box.IsFocused); // Tab goes on to the next control
        Assert.Equal("1 + 2", box.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void Enter_commits_the_text_only_while_no_completion_is_open()
    {
        var holder = new Holder();
        var (window, box) = Open();
        box.Bind(TextBox.TextProperty, new Binding(nameof(Holder.Text)) { Source = holder, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus });
        Type(window, "flo");
        Assert.True(box.IsCompletionOpen);
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None); // takes "floor(" and commits nothing
        Assert.Equal("floor(", box.Text);
        Assert.Equal("", holder.Text);
        Type(window, "2)");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal("floor(2)", holder.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void Enter_on_a_name_that_is_fully_typed_commits_at_once()
    {
        var holder = new Holder();
        var (window, box) = Open();
        box.Bind(TextBox.TextProperty, new Binding(nameof(Holder.Text)) { Source = holder, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus });
        Type(window, "t");
        Assert.Equal(["t", "treble", "tan"], box.Completions.Select(n => n.Name));
        bool? handled = null;
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => handled = e.Handled, RoutingStrategies.Bubble, true);
        Press(window, PhysicalKey.Enter);
        Assert.False(box.IsCompletionOpen);
        Assert.Equal(("t", "t"), (box.Text, holder.Text));
        Assert.False(handled);

        // A name that is not all there: Enter puts it and commits nothing.
        box.Text = "";
        Type(window, "si");
        Assert.Equal(["sin"], box.Completions.Select(n => n.Name));
        Press(window, PhysicalKey.Enter);
        Assert.Equal(("sin(", "t"), (box.Text, holder.Text));
        Assert.True(handled);
        // Tab on a name that is there closes the list and stays in the box.
        box.Text = "";
        Type(window, "t");
        Press(window, PhysicalKey.Tab);
        Assert.False(box.IsCompletionOpen);
        Assert.True(box.IsFocused);
        window.Close();
    }

    [AvaloniaFact]
    public void Accepting_is_an_edit_the_box_can_undo()
    {
        var (window, box) = Open();
        Type(window, "1 + sm");
        Press(window, PhysicalKey.Enter);
        Assert.Equal(("1 + smoothstep(", 15), (box.Text, box.CaretIndex));
        Assert.Equal((15, 15), (box.SelectionStart, box.SelectionEnd));
        Assert.True(box.CanUndo);
        box.Undo();
        Assert.Equal("1 + sm", box.Text);
        // In the middle of a word the rest of it goes too, and what follows stays.
        box.Text = "max(flo, 2)";
        box.CaretIndex = 6;
        Type(window, "o");
        Assert.Equal(["floor"], box.Completions.Select(n => n.Name));
        Press(window, PhysicalKey.Tab);
        Assert.Equal(("max(floor(, 2)", 10), (box.Text, box.CaretIndex));
        window.Close();
    }

    [AvaloniaFact]
    public void Undo_with_the_keyboard_does_not_open_the_list()
    {
        var (window, box) = Open();
        Type(window, "1 + sm");
        Press(window, PhysicalKey.Enter);
        Assert.Equal("1 + smoothstep(", box.Text);
        Assert.False(box.IsCompletionOpen);

        Press(window, PhysicalKey.Z, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("1 + sm", box.Text); // a name could be completed here, but nothing was typed
        Assert.False(box.IsCompletionOpen);
        // Deleting is typing.
        Press(window, PhysicalKey.Backspace);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("1 + s", box.Text);
        Assert.True(box.IsCompletionOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Only_what_the_user_types_opens_the_list_and_the_caret_is_the_real_one()
    {
        var (window, box) = Open("1+");
        box.Text = "si"; // set from outside (a binding, undo of the show) while the box has the focus; the caret is behind it
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, box.CaretIndex);
        Assert.False(box.IsCompletionOpen);
        box.Text = "s";
        Dispatcher.UIThread.RunJobs();
        Assert.False(box.IsCompletionOpen);

        // A letter typed before the same letter: the word at the caret is "s", not "ss".
        box.CaretIndex = 0;
        Type(window, "s");
        Assert.Equal(("ss", 1), (box.Text, box.CaretIndex));
        Assert.Equal(["sin", "sqrt", "step", "smoothstep"], box.Completions.Select(n => n.Name));
        // While it is open a text from outside leaves it to the caret: no name there, closed.
        box.Text = "";
        Dispatcher.UIThread.RunJobs();
        Assert.False(box.IsCompletionOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void Alt_down_lists_every_name_too()
    {
        var (window, box) = Open("be");
        Press(window, PhysicalKey.ArrowDown, RawInputModifiers.Alt);
        Assert.Equal(ExpressionCatalog.PerLed.Names.Count, box.Completions.Count);
        Assert.Equal("beat", box.SelectedCompletion?.Name);
        Assert.Equal(2, box.CaretIndex);
        Press(window, PhysicalKey.Enter);
        Assert.Equal("beat", box.Text);
        window.Close();
    }

    [AvaloniaFact]
    public void Selecting_text_keeps_the_colors()
    {
        var (window, box) = Open("sin(t) + foo");
        box.SelectionStart = 1;
        box.SelectionEnd = 5;
        var runs = Runs(box);
        Assert.Equal(Brush(box, "ExprFunctionBrush"), ColorOf(runs.Single(r => r.Start == 0 && r.End == 3).Look));
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(runs.Single(r => r.Start == 9).Look));

        // A theme with a color for selected text: that color inside the selection, the names' colors outside it.
        box.SelectionForegroundBrush = Brushes.White;
        runs = Runs(box);
        Assert.Equal(Brush(box, "ExprFunctionBrush"), ColorOf(runs.Single(r => r.Start == 0 && r.End == 1).Look));
        Assert.Equal(Colors.White, ColorOf(runs.Single(r => r.Start == 1 && r.End == 5).Look));
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(runs.Single(r => r.Start == 9).Look));
        box.SelectionEnd = 1;
        Assert.Equal(Brush(box, "ExprFunctionBrush"), ColorOf(Runs(box).Single(r => r.Start == 0 && r.End == 3).Look));
        window.Close();
    }

    /// <summary>The box's template in App.axaml (ControlTheme of c:ExpressionBox) is a copy of the Fluent theme's TextBox
    /// template of this version, with PART_TextPresenter as c:ExpressionPresenter and the popup added.</summary>
    [Fact]
    public void The_copied_text_box_template_is_that_of_this_avalonia()
    {
        Assert.True(typeof(TextBox).Assembly.GetName().Version?.ToString(3) == "12.2.2",
            "Avalonia is no longer 12.2.2: copy the template of src/Avalonia.Themes.Fluent/Controls/TextBox.xaml of the new version again into "
            + "the ControlTheme of c:ExpressionBox in src/LightShow.App/App.axaml (PART_TextPresenter as c:ExpressionPresenter, plus "
            + "PART_Completions), check ExpressionPresenter.CreateTextLayout against TextPresenter's, then change this number.");
    }

    [AvaloniaFact]
    public async Task Typing_a_description_builds_no_catalogue_per_key()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var designer = _show.Effects.Designer!;
        designer.AddParamCommand.Execute(DesignParamType.Number);
        _show.Effects.SelectedEffect = Info("expression");
        _show.Effects.AddLayerCommand.Execute(null);
        var layer = _show.Effects.SelectedLayer!;
        var window = Shown(new DesignerView { DataContext = designer });
        var description = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ParamDescription");
        var catalog = layer.ChannelCatalog;
        var listed = _show.Library.Items;

        Assert.True(description.Focus());
        Type(window, "How ");
        Type(window, "much");
        Assert.Same(catalog, layer.ChannelCatalog);
        Assert.Equal("", designer.Params[0].Description);
        // Leaving the box sets it: one new catalogue, the layers and the effect list as they were.
        window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ParamName").Focus();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("How much", _show.Effects.EditedDesign!.Params[0].Description);
        Assert.NotSame(catalog, layer.ChannelCatalog);
        Assert.Equal("How much", layer.ChannelCatalog.Complete("va").Single().Description);
        Assert.Same(layer, _show.Effects.SelectedLayer);
        Assert.Same(listed, _show.Library.Items);
        // The label is what the list shows while there is no description.
        designer.Params[0].Description = "";
        designer.Params[0].Label = "Amount";
        Assert.Equal("Amount", layer.ChannelCatalog.Complete("va").Single().Description);
        window.Close();
        await _show.CloseDesignCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    public async Task On_the_show_screen_the_keys_typed_into_a_formula_stay_there()
    {
        var view = new ShowView { DataContext = _show };
        var window = new Window { Width = 1400, Height = 800, Content = view };
        window.Show();
        _show.Entered();
        var timeline = _show.Timeline;
        timeline.SelectedEffect = Info("expression");
        timeline.AddClipCommand.Execute(null);
        timeline.SetLoopRange(2, 5);
        Dispatcher.UIThread.RunJobs();
        var box = view.GetVisualDescendants().OfType<ExpressionBox>().Where(b => b.IsEffectivelyVisible).ElementAt(1);
        Assert.Same(timeline.Editor, box.DataContext);
        Assert.Equal(timeline.Editor!.Channel1, box.Text);
        Assert.True(box.Focus());
        box.CaretIndex = box.Text!.Length;
        double at = timeline.Position;

        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Type(window, " ");
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.EndsWith(" ", box.Text);
        Assert.Equal(box.Text, timeline.Editor.Channel1);
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);

        // With the list open the keys are the list's.
        Type(window, "+ s");
        Assert.True(box.IsCompletionOpen);
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Equal("sqrt", box.SelectedCompletion?.Name);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.False(box.IsCompletionOpen);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None); // and closed: Esc is the text box's, not the loop's
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(at, timeline.Position);
        Assert.False(_show.IsPlaying);
        Assert.NotNull(timeline.LoopRange);
        await _show.LeaveAsync();
        window.Close();
    }

    [AvaloniaFact]
    public void The_box_colors_each_kind()
    {
        var (window, box) = Open("sin(t) + foo");
        Assert.Empty(box.GetVisualDescendants().OfType<Button>()); // the look of a text box, without its clear button
        var runs = Runs(box);
        var function = runs.Single(r => r.Start == 0);
        Assert.Equal(3, function.End);
        Assert.Equal(Brush(box, "ExprFunctionBrush"), ColorOf(function.Look));
        Assert.Null(function.Look!.TextDecorations);
        var unknown = runs.Single(r => r.Start == 9);
        Assert.Equal(12, unknown.End);
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(unknown.Look));
        Assert.NotEmpty(unknown.Look!.TextDecorations!);
        Assert.Equal(Brush(box, "ExprVariableBrush"), ColorOf(runs.Single(r => r.Start == 4).Look));
        // Operators and blanks are the text's own color.
        Assert.Equal((box.Foreground as ISolidColorBrush)?.Color, ColorOf(runs.Single(r => r.Start <= 7 && r.End > 7).Look));

        // Every kind has its color in both themes, and the colors follow the text and the catalogue.
        box.Text = "2 * bass + pi";
        runs = Runs(box);
        Assert.Equal(Brush(box, "ExprNumberBrush"), ColorOf(runs.Single(r => r.Start == 0).Look));
        Assert.Equal(Brush(box, "ExprMusicBrush"), ColorOf(runs.Single(r => r.Start == 4).Look));
        Assert.Equal(Brush(box, "ExprConstantBrush"), ColorOf(runs.Single(r => r.Start == 11).Look));
        box.Text = "x + speed";
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(Runs(box).Single(r => r.Start == 4).Look));
        box.Catalog = ExpressionCatalog.For(false, [new DesignParam { Name = "speed" }]);
        runs = Runs(box);
        Assert.Equal(Brush(box, "ExprParameterBrush"), ColorOf(runs.Single(r => r.Start == 4).Look));
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(runs.Single(r => r.Start == 0).Look)); // x is no name of a formula parameter

        string[] keys = ["ExprNumberBrush", "ExprVariableBrush", "ExprMusicBrush", "ExprFunctionBrush", "ExprParameterBrush", "ExprConstantBrush", "ExprErrorBrush"];
        var light = keys.Select(k => Brush(box, k)).ToList();
        window.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Dispatcher.UIThread.RunJobs();
        var dark = keys.Select(k => Brush(box, k)).ToList();
        Assert.All(light.Zip(dark), pair => Assert.NotEqual(pair.First, pair.Second));
        Assert.Equal(Color.Parse("#F48FB1"), ColorOf(Runs(box).Single(r => r.Start == 4).Look));
        window.Close();
    }

    [AvaloniaFact]
    public void Every_formula_field_is_an_expression_box()
    {
        var ctx = new EditorContext(_settings, a => a()) { Show = _doc.Show };
        var effect = new ExpressionEffect { Base = "frac(h)", Channel1 = "b", Channel2 = "0.5", Channel3 = "sin(t)" };
        var layer = new LayerViewModel(new Layer { Content = effect }, ctx);
        var window = Shown(new LayerEditorView { DataContext = layer });
        string[] formulas = ["frac(h)", "b", "0.5", "sin(t)"];
        var boxes = window.GetVisualDescendants().OfType<ExpressionBox>().ToList();
        Assert.Equal(formulas, boxes.Select(b => b.Text));
        Assert.All(boxes, b => Assert.Same(ExpressionCatalog.PerLed, b.Catalog));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), b => b is not ExpressionBox && formulas.Contains(b.Text));
        // What is typed is the channel, as before.
        boxes[1].Text = "b * 2";
        Assert.Equal("b * 2", effect.Channel1);
        window.Close();

        var speed = new ParamViewModel("speed", new ExpressionParam("0.5 + bass"), _ => { });
        window = Shown(new ParamEditorView { DataContext = speed });
        var formula = Assert.Single(window.GetVisualDescendants().OfType<ExpressionBox>());
        Assert.Equal("0.5 + bass", formula.Text);
        Assert.Same(ExpressionCatalog.Formula, formula.Catalog);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), b => b is not ExpressionBox && b.Text == "0.5 + bass");
        Assert.EndsWith("Ctrl+Space lists every name.", speed.FormulaHint);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Inside_a_design_completions_include_its_parameters()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var designer = _show.Effects.Designer!;
        designer.AddParamCommand.Execute(DesignParamType.Number);
        designer.Params[0].Name = "glow";
        foreach (string type in (string[])["spiral", "expression"])
        {
            _show.Effects.SelectedEffect = Info(type);
            _show.Effects.AddLayerCommand.Execute(null);
        }
        var layer = _show.Effects.SelectedLayer!;
        layer.Channel1 = "glow";
        Assert.Null(layer.Error1);
        var window = Shown(new LayerEditorView { DataContext = layer });
        var box = window.GetVisualDescendants().OfType<ExpressionBox>().ElementAt(1);
        Assert.Equal("glow", box.Text);
        Assert.Same(layer.ChannelCatalog, box.Catalog);
        Assert.Equal(["glow"], box.Catalog!.Complete("gl").Select(n => n.Name));
        Assert.Equal(Brush(box, "ExprParameterBrush"), ColorOf(Runs(box).Single().Look));
        // The formula of a parameter of an inner effect knows it too, but none of the per-LED names.
        var spiral = _show.Effects.Layers[0];
        Assert.Equal(["glow"], spiral.Params[0].FormulaCatalog.Complete("gl").Select(n => n.Name));
        Assert.Empty(spiral.Params[0].FormulaCatalog.Complete("x"));
        Assert.Same(spiral.Params[0].FormulaCatalog, spiral.Params[^1].FormulaCatalog); // one catalogue for all, not one each
        Assert.Same(spiral.ChannelCatalog, layer.ChannelCatalog);

        // The description shown in the list follows the designer, without a new catalogue per formula typed.
        var before = layer.ChannelCatalog;
        layer.Channel1 = "glow * 2";
        Assert.Same(before, layer.ChannelCatalog);
        designer.Params[0].Description = "How much it glows";
        Assert.Same(layer, _show.Effects.SelectedLayer);
        Assert.Equal("How much it glows", box.Catalog!.Complete("gl").Single().Description);
        Assert.Equal("How much it glows", spiral.Params[0].FormulaCatalog.Complete("gl").Single().Description);

        // A new name: the layers are shown again, with the names of now.
        designer.Params[0].Name = "shine";
        var renamed = _show.Effects.SelectedLayer!;
        Assert.Equal("shine * 2", renamed.Channel1);
        Assert.Equal(["shine"], renamed.ChannelCatalog.Complete("sh").Select(n => n.Name));
        Assert.Empty(renamed.ChannelCatalog.Complete("gl"));
        window.Close();
        await _show.CloseDesignCommand.ExecuteAsync(null);

        // Outside a design the name is unknown.
        var outside = new LayerViewModel(new Layer { Content = new ExpressionEffect() }, new EditorContext(_settings, a => a()) { Show = _doc.Show });
        outside.Channel1 = "glow";
        Assert.Equal("Unknown variable 'glow' at position 0.", outside.Error1);
        window = Shown(new LayerEditorView { DataContext = outside });
        box = window.GetVisualDescendants().OfType<ExpressionBox>().ElementAt(1);
        Assert.Equal(TokenKind.Unknown, box.Catalog!.Tokenize("glow").Single().Kind);
        Assert.Equal(Brush(box, "ExprErrorBrush"), ColorOf(Runs(box).Single().Look));
        window.Close();
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;

    /// <summary>Not a test: draws the effect designer with the list of names open under a channel, to look at it.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_completion_popup</c>.</summary>
    [AvaloniaFact]
    public Task Screenshot_of_the_completion_popup() => Screenshot("completion.png", all: true);

    /// <summary>Not a test: the same with the list that opens by itself while "sp" is typed.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_completions_while_typing</c>.</summary>
    [AvaloniaFact]
    public Task Screenshot_of_the_completions_while_typing() => Screenshot("completion-typing.png", all: false);

    private async Task Screenshot(string file, bool all)
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshot.");
        string png = TestAppBuilder.ShotPath("2026-12-22-designed-effects", file);

        const int leds = 300;
        var tree = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", leds, ColorFormat.Rgb)]);
        tree.Name = "Christmas tree";
        for (int i = 0; i < leds; i++)
        {
            float h = i / (float)leds, r = 0.6f * (1 - h), a = i * 0.35f;
            tree.Leds[i].Position = new Vector3(r * MathF.Cos(a), r * MathF.Sin(a), 1.8f * h);
        }
        _ws.DeleteInstallation("a");
        _ws.SaveInstallation("tree", tree);

        PageViewModel[] pages = [new("Devices", "Setup"), new("Installations", "Setup"), new("Scan"), _show, new("Bake", "Output"), new("Backup", "Output"), new("Settings")];
        var shell = new ShellViewModel(pages, new StartupInfo(), _engine, _doc, settings: _settings);
        var window = new Window { Width = 1400, Height = 860, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();

        await _show.NewDesignCommand.ExecuteAsync(null);
        var (effects, designer) = (_show.Effects, _show.Effects.Designer!);
        designer.Name = "Glowing spiral";
        designer.Description = "A spiral in your colors with an afterglow.";
        foreach (var type in (DesignParamType[])[DesignParamType.Number, DesignParamType.Color, DesignParamType.Palette]) designer.AddParamCommand.Execute(type);
        (designer.Params[0].Name, designer.Params[0].Label, designer.Params[0].Unit, designer.Params[0].Max, designer.Params[0].Description) = ("speed", "Speed", "turns/s", 4, "How fast it turns");
        (designer.Params[1].Name, designer.Params[1].ColorHex) = ("tint", "#FF9040");
        designer.Params[2].Name = "glow";
        effects.SelectedEffect = Info("expression");
        effects.AddLayerCommand.Execute(null);
        var layer = effects.SelectedLayer!;
        (layer.Mode, layer.Base, layer.Channel1, layer.Channel2, layer.Channel3) = (ExpressionMode.Rgb, "frac(h - t * speed)", "", "tint.g * b + foo", "tint.b * bass");
        Dispatcher.UIThread.RunJobs();

        _show.OnLights = false;
        await _show.PlayPauseCommand.ExecuteAsync(null);
        await Until(() => _show.Colors != null, "a frame in the view");
        var box = window.GetVisualDescendants().OfType<ExpressionBox>().Where(b => b.IsEffectivelyVisible).ElementAt(1);
        Assert.True(box.Focus());
        Type(window, "sin(t) * s");
        Type(window, "p");
        if (all) window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
        Assert.True(box.IsCompletionOpen);
        Assert.Equal("speed", box.SelectedCompletion?.Name);
        Assert.Equal(all ? box.Catalog!.Names.Count : 1, box.Completions.Count);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();

        using (var frame = window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
            frame.Save(png);
#pragma warning restore CS0618
        }
        Assert.True(new FileInfo(png).Length > 10_000, "The picture is empty: " + png);
        await _show.LeaveAsync();
        window.Close();
    }
}
