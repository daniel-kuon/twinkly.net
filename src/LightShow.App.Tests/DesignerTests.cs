using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>The effect designer: a mode of the Show screen that edits the layers and parameters of a designed effect.</summary>
public sealed class DesignerTests : IAsyncDisposable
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

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-designer-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly SilentPlayer _player = new();
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;
    private readonly ShowDocument _doc;
    private readonly ShowViewModel _show;

    public DesignerTests()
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

    /// <summary>Waits while the engine's clock goes on.</summary>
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

    /// <summary>A new design open in the designer, with a number parameter "glow" and an expression layer whose red is <paramref name="red"/>.</summary>
    private async Task<DesignedEffect> Glow(string red)
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var designer = _show.Effects.Designer!;
        designer.AddParamCommand.Execute(DesignParamType.Number);
        designer.Params[0].Name = "glow";
        _show.Effects.SelectedEffect = Info("expression");
        _show.Effects.AddLayerCommand.Execute(null);
        var layer = _show.Effects.Layers[0];
        (layer.Mode, layer.Channel1, layer.Channel2, layer.Channel3) = (ExpressionMode.Rgb, red, "0", "0");
        return _show.Effects.EditedDesign!;
    }

    [AvaloniaFact]
    public async Task Saving_a_scene_as_effect_makes_a_design_and_opens_it_in_the_designer()
    {
        _show.Entered();
        _show.EditedScene = _show.Effects.Scenes[0];
        _show.Effects.AddLayerCommand.Execute(null); // a new show has one layer; now two
        await _show.SaveSceneAsEffectCommand.ExecuteAsync(null);
        var design = Assert.Single(_doc.Show.Designs);
        Assert.Equal("Scene 1", design.Name);
        Assert.Equal(2, design.Layers.Count);
        Assert.NotSame(_doc.Show.Scenes[0].Layers[0], design.Layers[0]);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.True(_show.IsDesignMode);
        Assert.Same(design, _show.Effects.EditedDesign);
        Assert.Equal(2, _show.Effects.Layers.Count);
        Assert.Same(design.Layers[0], _show.Effects.Layers[0].Layer);
        Assert.DoesNotContain(_show.Library.Items, i => i.IsDesign); // the designer hides My effects
        await _show.CloseDesignCommand.ExecuteAsync(null);
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        Assert.Null(_show.Effects.EditedDesign);
        var item = Assert.Single(_show.Library.Items, i => i.IsDesign); // the timeline's list has it, first
        Assert.Equal(("Scene 1", DesignedEffect.Family, design.Id), (item.Name, item.FamilyHeader, item.DesignId));
        Assert.Same(_doc.Show, item.Show);
        Assert.Same(item, _show.Library.Items[0]);

        // The same name again gets a number; the scene's layers are the scene's again once the designer is closed.
        _show.EditedScene = _show.Effects.Scenes[0];
        Assert.Same(_doc.Show.Scenes[0].Layers[0], _show.Effects.Layers[0].Layer);
        Assert.Contains(_show.Library.Items, i => i.IsDesign); // the scene editor lists My effects
        await _show.SaveSceneAsEffectCommand.ExecuteAsync(null);
        Assert.Equal(["Scene 1", "Scene 1 (2)"], _doc.Show.Designs.Select(d => d.Name));
    }

    [AvaloniaFact]
    public async Task The_designer_lights_nothing_until_play_and_done_switches_off()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.False(_engine.IsRunning);
        await _show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_engine.IsRunning, _show.Status);
        await _show.CloseDesignCommand.ExecuteAsync(null);
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Equal(ShowMode.Timeline, _show.Mode);
    }

    [AvaloniaFact]
    public async Task Going_from_the_designer_to_a_scene_switches_off_and_closes_the_design()
    {
        _show.Entered();
        await _show.NewDesignCommand.ExecuteAsync(null);
        await _show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_engine.IsRunning, _show.Status);
        _show.EditedScene = _show.Effects.Scenes[0];
        await Until(() => !_engine.IsRunning, "the designer's lights to go off");
        Assert.True(_device.IsOff);
        Assert.Equal(ShowMode.Scene, _show.Mode);
        Assert.Null(_show.Effects.EditedDesign);
        Assert.Same(_doc.Show.Scenes[0].Layers[0], _show.Effects.Layers[0].Layer);

        // And leaving the page from the designer.
        await _show.EditDesignCommand.ExecuteAsync(_doc.Show.Designs[0]);
        await _show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_engine.IsRunning, _show.Status);
        await _show.LeaveAsync();
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
    }

    [AvaloniaFact]
    public async Task Saving_a_preset_as_effect_makes_a_one_layer_design()
    {
        _ws.Presets.Save("Warm sweep", new PlaneSweep());
        _show.Library.Selected = _show.Library.Items.First(i => i.IsPreset);
        await _show.SavePresetAsEffectCommand.ExecuteAsync(null);
        var design = Assert.Single(_doc.Show.Designs);
        Assert.Equal("Warm sweep", design.Name);
        Assert.IsType<PlaneSweep>(Assert.Single(design.Layers).Content);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.False(_engine.IsRunning);
    }

    [AvaloniaFact]
    public async Task The_selected_design_is_edited_from_the_library()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        await _show.CloseDesignCommand.ExecuteAsync(null);
        _show.Entered();
        await _show.EditSelectedDesignCommand.ExecuteAsync(null); // a built-in effect is selected: nothing
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        _show.Library.Selected = _show.Library.Items.First(i => i.IsDesign);
        await _show.EditSelectedDesignCommand.ExecuteAsync(null);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.Same(_doc.Show.Designs[0], _show.Effects.EditedDesign);

        // From a scene, where the design is the picked effect: the designer's list has no designs, so the effect
        // picked before it is the picked one again.
        _show.EditedScene = _show.Effects.Scenes[0];
        _show.Library.Selected = _show.Library.Items.First(i => i.Info.TypeName == "fire");
        _show.Library.Selected = _show.Library.Items.First(i => i.IsDesign);
        Assert.Equal(_doc.Show.Designs[0].Id, DesignedEffect.IdOf(_show.Effects.SelectedEffect));
        await _show.EditSelectedDesignCommand.ExecuteAsync(null);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.Equal("fire", _show.Effects.SelectedEffect.TypeName);
        Assert.Equal("fire", _show.Library.Selected?.Info.TypeName);
        Assert.Null(_show.Library.Selected is { IsDesign: true } ? _show.Library.Selected : null);
    }

    [AvaloniaFact]
    public async Task Playing_a_design_uses_its_parameter_defaults()
    {
        var design = await Glow("glow");
        Assert.Equal(0.5f, design.Params[0].Default);
        Assert.Null(_show.Effects.Layers[0].Error1); // the name is known inside the design
        _show.OnLights = false;
        await _show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_show.IsPlaying, _show.Status);
        await Until(() => _show.Colors?[0].R is > 0.49f and < 0.51f, "the default to show");
        Assert.False(_engine.IsRunning); // 3D only

        // The default is edited while it plays: the loop follows.
        _show.Effects.Designer!.Params[0].Default = 1;
        await Until(() => _show.Colors?[0].R is > 0.99f, "the new default to show");
        await _show.StopCommand.ExecuteAsync(null);

        // Preview loops the whole design too.
        await _show.Effects.PreviewCommand.ExecuteAsync(null);
        Assert.True(_show.IsPlaying, _show.Status);
        await _show.StopCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    public async Task Parameter_names_are_checked_before_they_are_stored()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var (designer, design) = (_show.Effects.Designer!, _show.Effects.EditedDesign!);
        designer.AddParamCommand.Execute(DesignParamType.Number);
        var first = designer.Params[0];
        Assert.Equal(("value", 0.5, 0.0, 1.0, 0.01), (first.Name, first.Default, first.Min, first.Max, first.Step));
        first.Name = "sin";
        Assert.Equal("'sin' is a built-in name of formulas; pick another.", first.NameError);
        Assert.Equal("value", design.Params[0].Name);
        first.Name = "value"; // typed back
        Assert.Null(first.NameError);

        designer.AddParamCommand.Execute(DesignParamType.Number);
        Assert.Equal("value2", designer.Params[1].Name);
        designer.Params[1].Name = "Value";
        Assert.Equal("Another parameter is already called 'Value'.", designer.Params[1].NameError);
        Assert.Equal("value2", design.Params[1].Name);
        designer.Params[1].Name = "VALUE2"; // only the case changes
        Assert.Null(designer.Params[1].NameError);
        Assert.Equal("VALUE2", design.Params[1].Name);

        designer.AddParamCommand.Execute(DesignParamType.Color);
        designer.AddParamCommand.Execute(DesignParamType.Palette);
        designer.AddParamCommand.Execute(DesignParamType.Number);
        Assert.Equal(["value", "VALUE2", "color", "palette", "value3"], design.Params.Select(p => p.Name));
        Assert.True(designer.Params[2].IsColor && designer.Params[3].IsPalette && designer.Params[4].IsNumber);
        designer.RemoveParamCommand.Execute(designer.Params[2]);
        Assert.Equal(["value", "VALUE2", "palette", "value3"], design.Params.Select(p => p.Name));
    }

    [AvaloniaFact]
    public async Task A_range_must_have_room_and_the_default_stays_inside()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var (designer, design) = (_show.Effects.Designer!, _show.Effects.EditedDesign!);
        designer.AddParamCommand.Execute(DesignParamType.Number);
        var p = designer.Params[0];
        p.Min = 2;
        Assert.Equal("Min must be below max.", p.RangeError);
        Assert.Equal((0f, 1f), (design.Params[0].Min, design.Params[0].Max));
        p.Max = 4;
        Assert.Null(p.RangeError);
        Assert.Equal((2f, 4f, 2f), (design.Params[0].Min, design.Params[0].Max, design.Params[0].Default));
        Assert.Equal(2, p.Default);
        p.Default = 9;
        Assert.Equal((4d, 4f), (p.Default, design.Params[0].Default));
        p.ColorHex = "#FF8000";
        Assert.Equal(new Rgb(1, 128 / 255f, 0), design.Params[0].Color);
        p.ColorHex = "nonsense";
        Assert.Equal("#FF8000", p.ColorHex);
        (p.Label, p.Description, p.Unit, p.Step) = ("Amount", "How much", "×", 0.5);
        Assert.Equal(("Amount", "How much", "×", 0.5f), (design.Params[0].Label, design.Params[0].Description, design.Params[0].Unit, design.Params[0].Step));
        p.DefaultPalette = p.Palettes.First(c => c.Name != "Rainbow");
        Assert.Equal(p.DefaultPalette.Name, design.Params[0].Palette);
        designer.Name = "Glowing";
        designer.Description = "Mine";
        Assert.Equal(("Glowing", "Mine"), (design.Name, design.Description));
    }

    [AvaloniaFact]
    public async Task A_range_that_moves_the_default_is_one_undo_step()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        _show.Effects.Designer!.AddParamCommand.Execute(DesignParamType.Number);
        _show.Effects.Designer.Params[0].Min = 0.75; // the default 0.5 follows
        var p = _doc.Show.Designs[0].Params[0];
        Assert.Equal((0.75f, 1f, 0.75f), (p.Min, p.Max, p.Default));
        _show.UndoCommand.Execute(null);
        p = _doc.Show.Designs[0].Params[0];
        Assert.Equal((0f, 1f, 0.5f), (p.Min, p.Max, p.Default));
        var shown = _show.Effects.Designer!.Params[0];
        Assert.Equal((0d, 0.5), (shown.Min, shown.Default));
    }

    [AvaloniaFact]
    public async Task Two_designs_cannot_have_the_same_name()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        await _show.CloseDesignCommand.ExecuteAsync(null);
        await _show.NewDesignCommand.ExecuteAsync(null);
        var (designer, design) = (_show.Effects.Designer!, _doc.Show.Designs[1]);
        Assert.Equal("Effect (2)", design.Name);
        designer.Name = "effect";
        Assert.Equal("Another effect is already called 'effect'.", designer.NameError);
        Assert.Equal("Effect (2)", design.Name);
        designer.Name = " ";
        Assert.Equal("Give the effect a name.", designer.NameError);
        Assert.Equal("Effect (2)", design.Name);
        designer.Name = "EFFECT (2)"; // its own name in another case
        Assert.Null(designer.NameError);
        Assert.Equal("EFFECT (2)", design.Name);
    }

    [AvaloniaFact]
    public async Task Typing_the_name_it_has_is_no_undo_step()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var designer = _show.Effects.Designer!;
        designer.Name = "Glowing";
        designer.Description = "Mine";
        designer.Name = "Glowing "; // the same name once trimmed
        _show.UndoCommand.Execute(null);
        Assert.Equal(("Glowing", ""), (_doc.Show.Designs[0].Name, _doc.Show.Designs[0].Description));
    }

    [AvaloniaFact]
    public async Task A_parameter_with_a_broken_name_is_shown_and_can_be_named()
    {
        var design = new DesignedEffect
        {
            Name = "Broken",
            Params = [new DesignParam { Name = "" }, new DesignParam { Name = "glow" }],
            Layers = [new Layer { Content = new ExpressionEffect { Channel1 = "glow + 1" } }],
        };
        _doc.Show.Designs.Add(design);
        await _show.EditDesignCommand.ExecuteAsync(design);
        var p = _show.Effects.Designer!.Params[0];
        Assert.Equal(("", "Give the parameter a name."), (p.Name, p.NameError));
        p.Name = "speed";
        Assert.Null(p.NameError);
        Assert.Equal(["speed", "glow"], design.Params.Select(x => x.Name));
        Assert.Equal("glow + 1", ((ExpressionEffect)design.Layers[0].Content).Channel1); // nothing referred to the empty name
    }

    [AvaloniaFact]
    public async Task Renaming_a_parameter_in_the_designer_is_one_undo_step()
    {
        var design = await Glow("glow * 2");
        _show.Effects.Designer!.Params[0].Name = "shine";
        Assert.Equal("shine * 2", ((ExpressionEffect)design.Layers[0].Content).Channel1);
        Assert.Equal("shine * 2", _show.Effects.Layers[0].Channel1); // the layer editor was built again
        Assert.Null(_show.Effects.Layers[0].Error1);

        _show.UndoCommand.Execute(null);
        var back = _doc.Show.Designs[0];
        Assert.NotSame(design, back); // undo brings new objects: the designer follows them
        Assert.Same(back, _show.Effects.EditedDesign);
        Assert.Equal("glow * 2", ((ExpressionEffect)back.Layers[0].Content).Channel1);
        Assert.Equal(["glow"], _show.Effects.Designer!.Params.Select(p => p.Name));
        Assert.Same(back.Layers[0], _show.Effects.Layers[0].Layer);
        Assert.Equal(ShowMode.Design, _show.Mode);

        // An edit after the undo lands on the new objects.
        _show.Effects.Designer.Params[0].Default = 0.25;
        Assert.Equal(0.25f, back.Params[0].Default);
        _show.RedoCommand.Execute(null); // nothing to redo after an edit
        Assert.Equal("glow", _doc.Show.Designs[0].Params[0].Name);
    }

    [AvaloniaFact]
    public async Task A_formula_of_a_layer_in_a_design_is_checked_against_its_parameters()
    {
        await Glow("glow");
        _show.Effects.SelectedEffect = Info("chase");
        _show.Effects.AddLayerCommand.Execute(null);
        var speed = _show.Effects.Layers[1].Params[0];
        speed.Kind = ParamKind.Formula;
        speed.Formula = "glow * 2";
        Assert.Null(speed.FormulaError);
        speed.Formula = "Glow * 2";
        Assert.Equal("Unknown variable 'Glow' (names are case-sensitive: did you mean 'glow'?) at position 0.", speed.FormulaError);

        // Removing the parameter leaves the formula as written, with its name unknown.
        _show.Effects.Designer!.RemoveParamCommand.Execute(_show.Effects.Designer.Params[0]);
        Assert.Equal("Unknown variable 'glow' at position 0.", _show.Effects.Layers[0].Error1);
    }

    [AvaloniaFact]
    public async Task Undo_that_removes_the_design_closes_the_designer()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        Assert.Equal("Effect", Assert.Single(_doc.Show.Designs).Name);
        _show.UndoCommand.Execute(null);
        Assert.Empty(_doc.Show.Designs);
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        Assert.Null(_show.Effects.EditedDesign);
        Assert.Null(_show.Effects.Designer);
        _show.RedoCommand.Execute(null); // made in the timeline now: the design is back, the designer stays closed
        Assert.Single(_doc.Show.Designs);
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        Assert.Contains(_show.Library.Items, i => i.IsDesign);
    }

    [AvaloniaFact]
    public async Task A_design_cannot_hold_group_copies_or_designed_effects()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        await _show.CloseDesignCommand.ExecuteAsync(null);
        await _show.NewDesignCommand.ExecuteAsync(null);
        var (other, design) = (_doc.Show.Designs[0], _doc.Show.Designs[1]);
        Assert.Same(design, _show.Effects.EditedDesign);
        _show.Effects.SelectedEffect = other.ToInfo();
        _show.Effects.AddLayerCommand.Execute(null);
        Assert.Empty(design.Layers);
        Assert.Empty(_show.Effects.Layers);
        Assert.Equal("A designed effect cannot contain group copies or other designed effects.", _show.Status);

        // A scene with a designed effect in it cannot become one either.
        await _show.CloseDesignCommand.ExecuteAsync(null);
        _show.EditedScene = _show.Effects.Scenes[0];
        _show.Effects.SelectedEffect = other.ToInfo();
        _show.Effects.AddLayerCommand.Execute(null);
        Assert.IsType<DesignedEffectInstance>(_doc.Show.Scenes[0].Layers[^1].Content);
        await _show.SaveSceneAsEffectCommand.ExecuteAsync(null);
        Assert.Equal(2, _doc.Show.Designs.Count);
        Assert.Equal(ShowMode.Scene, _show.Mode);
        Assert.StartsWith("A designed effect cannot contain", _show.Status);
    }

    [AvaloniaFact]
    public async Task Removing_a_used_design_is_refused()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var design = _doc.Show.Designs[0];
        await _show.CloseDesignCommand.ExecuteAsync(null);
        _show.Timeline.SelectedEffect = design.ToInfo();
        _show.Timeline.AddClipCommand.Execute(null);
        await _show.EditDesignCommand.ExecuteAsync(design);
        Assert.False(_show.Effects.IsDesignUnused); // the flyout's button is off while a clip uses it
        await _show.Effects.RemoveDesignCommand.ExecuteAsync(null);
        Assert.Same(design, Assert.Single(_doc.Show.Designs));
        Assert.Equal("'Effect' is used by 1 clip(s) or layer(s); remove those first.", _show.Status);
        Assert.Equal(ShowMode.Design, _show.Mode);

        // Unused, it goes in one step that undo takes back.
        _show.Timeline.RemoveClipsCommand.Execute(null);
        Assert.True(_show.Effects.IsDesignUnused);
        await _show.Effects.RemoveDesignCommand.ExecuteAsync(null);
        Assert.Empty(_doc.Show.Designs);
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        _show.UndoCommand.Execute(null);
        Assert.Equal("Effect", Assert.Single(_doc.Show.Designs).Name);
    }

    [AvaloniaFact]
    public async Task Number_fields_of_a_parameter_take_comma_and_point()
    {
        await _show.NewDesignCommand.ExecuteAsync(null);
        var designer = _show.Effects.Designer!;
        designer.AddParamCommand.Execute(DesignParamType.Number);
        var window = new Window { Width = 900, Height = 500, Content = new DesignerView { DataContext = designer } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        TextBox Box(string name) => window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == name);
        void Type(string name, string text)
        {
            var box = Box(name);
            box.Focus();
            box.Text = text;
            Box("DesignName").Focus(); // away: the number is taken when the focus leaves
            Dispatcher.UIThread.RunJobs();
        }

        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var model = _show.Effects.EditedDesign!.Params[0];
            Type("MaxBox", "0.75");
            Assert.Equal(0.75f, model.Max);
            Assert.Equal("0,75", Box("MaxBox").Text);
            Type("DefaultBox", "0,25");
            Assert.Equal(0.25f, model.Default);
            Type("DefaultBox", "3"); // above the range: brought back in, and shown so
            Assert.Equal((0.75f, "0,75"), (model.Default, Box("DefaultBox").Text));
            Type("MinBox", "abc"); // no number: the value stays
            Assert.Equal(0f, model.Min);
            Type("ParamName", "amount");
            Assert.Equal("amount", model.Name);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
        window.Close();
    }

    // ----- using a designed effect -----

    /// <summary>A design "Glow" in the open show: a number "speed", a color "tint" and a palette "glow".</summary>
    private DesignedEffect GlowDesign()
    {
        var design = new DesignedEffect
        {
            Name = "Glow",
            Layers = [new Layer { Content = new HeightGradient() }],
            Params =
            [
                new DesignParam { Name = "speed", Label = "Speed", Description = "How fast", Min = 0, Max = 4, Unit = "×", Step = 0.5f },
                new DesignParam { Name = "tint", Type = DesignParamType.Color, Color = new Rgb(1, 0, 0) },
                new DesignParam { Name = "glow", Type = DesignParamType.Palette, Palette = "Ice", Description = "Its colors" },
            ],
        };
        _doc.Show.Designs.Add(design);
        return design;
    }

    private EditorContext Context() => new(_settings, a => a()) { Show = _doc.Show };

    [Fact]
    public void A_use_shows_only_the_defined_parameters()
    {
        var design = GlowDesign();
        var layer = new LayerViewModel(new Layer { Content = new DesignedEffectInstance { DefinitionId = design.Id } }, Context());
        Assert.True(layer.IsDesign);
        Assert.False(layer.IsMissingDesign);
        Assert.Equal("Glow", layer.Title);
        var speed = Assert.Single(layer.Params);
        Assert.Equal(("Speed", 0.0, 4.0, "×", "How fast", 0.5), (speed.Label, speed.Min, speed.Max, speed.Unit, speed.Help, speed.Step));
        Assert.Equal(0, speed.Value);
        var tint = Assert.Single(layer.DesignColors);
        Assert.Equal(("Tint", "#FF0000", null), (tint.Label, tint.ColorHex, tint.Help));
        var glow = Assert.Single(layer.DesignPalettes);
        Assert.Equal(("Glow", "Ice", "Its colors"), (glow.Label, glow.SelectedPalette?.Name, glow.Help));
        Assert.False(layer.HasEffectSection || layer.HasColorSection || layer.HasPosition || layer.IsExpression);

        // An ordinary layer has none of it.
        var plain = new LayerViewModel(new Layer { Content = new Chase() }, Context());
        Assert.False(plain.IsDesign);
        Assert.Empty(plain.DesignColors);
        Assert.Equal(ParamHelp.For("speed"), plain.Params.First(p => p.Name == "speed").Help);
    }

    [Fact]
    public void A_value_set_on_a_use_stays_with_that_use()
    {
        var design = GlowDesign();
        var (instance, other) = (new DesignedEffectInstance { DefinitionId = design.Id }, new DesignedEffectInstance { DefinitionId = design.Id });
        var layer = new LayerViewModel(new Layer { Content = instance }, Context());
        layer.Params[0].Value = 2;
        Assert.Equal(new ConstantParam(2), instance.Params["speed"]);
        Assert.False(other.Params.ContainsKey("speed"));
        Assert.Equal(0f, design.Params[0].Default);

        layer.Params[0].Value = 9; // above the range: the use renders 4, so the box says 4
        Assert.Equal((4d, new ConstantParam(4)), (layer.Params[0].Value, instance.Params["speed"]));
        layer.Params[0].Kind = ParamKind.Formula; // the mode switch works as for any number
        layer.Params[0].Formula = "1 + bass";
        Assert.Equal(new ExpressionParam("1 + bass"), instance.Params["speed"]);
        Assert.Null(layer.Params[0].FormulaError);

        layer.DesignColors[0].ColorHex = "#0000FF";
        Assert.Equal(new Rgb(0, 0, 1), instance.Colors["tint"]);
        layer.DesignPalettes[0].SelectedPalette = layer.DesignPalettes[0].Choices.First(c => c.Name == "Fire");
        Assert.Equal("Fire", instance.Palettes["glow"]);
        Assert.Empty(other.Colors);
        Assert.Empty(other.Palettes);
        Assert.Equal((new Rgb(1, 0, 0), "Ice"), (design.Params[1].Color, design.Params[2].Palette));

        // The editor of the use shows what was set when it is built again.
        var again = new LayerViewModel(new Layer { Content = instance }, Context());
        Assert.Equal((ParamKind.Formula, "#0000FF", "Fire"), (again.Params[0].Kind, again.DesignColors[0].ColorHex, again.DesignPalettes[0].SelectedPalette?.Name));
    }

    [AvaloniaFact]
    public async Task Edit_design_from_a_clip_opens_the_designer()
    {
        var design = GlowDesign();
        _show.Entered();
        _show.Timeline.SelectedEffect = design.ToInfo();
        _show.Timeline.AddClipCommand.Execute(null);
        Assert.Equal("Glow", _show.Timeline.SelectedClip!.Title);
        Assert.True(_show.Timeline.Editor!.IsDesign);
        _show.Timeline.SeekCommand.Execute(3.0);
        _show.Timeline.Editor.EditDesignCommand.Execute(null);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.Same(design, _show.Effects.EditedDesign);
        await Until(() => !_show.IsSwitching, "the timeline's lights to go off");
        Assert.False(_engine.IsRunning);

        // What the designer changed shows on the clip when it is done.
        _show.Effects.Designer!.Name = "Shine";
        _show.Effects.Designer.Params[0].Label = "Tempo";
        await _show.CloseDesignCommand.ExecuteAsync(null);
        Assert.Equal(3, _show.Timeline.Position); // coming back reads the clips again; the playhead stays and nothing starts
        Assert.False(_show.IsPlaying || _engine.IsRunning);
        Assert.Equal("Shine", _show.Timeline.SelectedClip!.Title);
        Assert.Equal(("Shine", "Tempo"), (_show.Timeline.Editor!.Title, _show.Timeline.Editor.Params[0].Label));

        // And from a layer of a scene.
        _show.EditedScene = _show.Effects.Scenes[0];
        _show.Effects.SelectedEffect = design.ToInfo();
        _show.Effects.AddLayerCommand.Execute(null);
        Assert.True(_show.Effects.SelectedLayer!.IsDesign);
        _show.Effects.SelectedLayer.EditDesignCommand.Execute(null);
        Assert.Equal(ShowMode.Design, _show.Mode);
        Assert.Same(design, _show.Effects.EditedDesign);
    }

    [AvaloniaFact]
    public async Task Palette_fields_inside_a_design_offer_its_palette_parameters()
    {
        var design = GlowDesign();
        await _show.EditDesignCommand.ExecuteAsync(design);
        var layer = _show.Effects.Layers[0];
        var choice = Assert.Single(layer.Palettes!, p => p.Name.StartsWith("param:"));
        Assert.Equal(("param:glow", "parameter: glow", "parameter: glow"), (choice.Name, choice.ToString(), choice.Shown));
        Assert.Equal(Palette.BuiltIn.First(p => p.Name == "Ice").Stops, choice.Stops); // the colors of its default
        layer.SelectedPalette = choice;
        Assert.Equal("param:glow", layer.PaletteName);
        Assert.Equal("param:glow", ((HeightGradient)design.Layers[0].Content).PaletteName);

        // A palette parameter added while the layer is open is offered at once; a removed one is the unknown name it now is.
        _show.Effects.Designer!.AddParamCommand.Execute(DesignParamType.Palette);
        layer = _show.Effects.Layers[0];
        Assert.Equal(["param:glow", "param:palette"], layer.Palettes!.Where(p => p.Display != null).Select(p => p.Name));
        _show.Effects.Designer.RemoveParamCommand.Execute(_show.Effects.Designer.Params.Last());
        Assert.Equal(["param:glow"], _show.Effects.Layers[0].Palettes!.Where(p => p.Display != null).Select(p => p.Name));

        // Outside a design no such entry.
        await _show.CloseDesignCommand.ExecuteAsync(null);
        var outside = new LayerViewModel(new Layer { Content = new HeightGradient() }, Context());
        Assert.DoesNotContain(outside.Palettes!, p => p.Name.StartsWith("param:"));
        Assert.All(outside.Palettes!, p => Assert.Equal(p.Name, p.ToString()));
    }

    [AvaloniaFact]
    public void A_missing_design_is_reported()
    {
        _doc.Show.Timelines.Insert(0, new Timeline
        {
            Name = "Song", Length = 10,
            Tracks = [new Track { Name = "Track 1", Clips = [new Clip { Duration = 2, Content = new DesignedEffectInstance { DefinitionId = "gone" } }] }],
        });
        _show.Entered();
        Assert.Contains(DesignedEffectInstance.MissingDesign, _show.Notice);
        Assert.Equal(DesignedEffectInstance.MissingDesign, _show.Timeline.Notice); // each part says it by itself
        Assert.Equal(DesignedEffectInstance.MissingDesign, _show.Effects.Notice);
        Assert.Single(_show.Notice!.Split('\n'), l => l == DesignedEffectInstance.MissingDesign); // both parts say it; once is enough
        var clip = Assert.Single(_show.Timeline.Clips);
        Assert.Equal("(missing effect)", clip.Title);

        _show.Timeline.Select(clip);
        var editor = _show.Timeline.Editor!;
        Assert.True(editor.IsDesign && editor.IsMissingDesign);
        Assert.Equal("Missing effect", editor.Title);
        Assert.Empty(editor.Params);
        Assert.False(editor.EditDesignCommand.CanExecute(null));

        _show.Timeline.RemoveClipsCommand.Execute(null);
        Assert.Null(_show.Timeline.Notice);
    }

    [AvaloniaFact]
    public void Adding_a_designed_effect_from_the_library_places_a_linked_clip()
    {
        var design = GlowDesign();
        _show.Entered();
        _show.Timeline.SelectedEffect = design.ToInfo();
        _show.Timeline.AddClipCommand.Execute(null);
        var use = Assert.IsType<DesignedEffectInstance>(Assert.Single(_show.Timeline.Clips).Clip.Content);
        Assert.Equal(design.Id, use.DefinitionId);
        Assert.Empty(use.Params); // no values of its own: the design's defaults
        Assert.Null(_show.Notice);
    }

    [AvaloniaFact]
    public async Task An_empty_design_says_how_to_fill_it_and_takes_dropped_effects()
    {
        _show.Entered();
        var view = new ShowView { DataContext = _show };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        await _show.NewDesignCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        var hint = view.FindControl<TextBlock>("NoLayers")!;
        Assert.True(hint.IsEffectivelyVisible);

        Drop(hint, "sparkle");
        Assert.False(hint.IsEffectivelyVisible);
        Drop(view.FindControl<LightShow.App.Controls.PointCloudView>("Lights")!, "fire");
        Assert.Equal(["Sparkle", "Fire"], _show.Effects.Layers.Select(l => l.Layer.Content.GetType().Name));

        // The timeline has its lanes for that: the lights take nothing there.
        await _show.CloseDesignCommand.ExecuteAsync(null);
        Drop(view.FindControl<LightShow.App.Controls.PointCloudView>("Lights")!, "fire");
        Assert.Equal(2, Assert.Single(_doc.Show.Designs!).Layers.Count);
        window.Close();

        void Drop(Control on, string effect)
        {
            var data = new Avalonia.Input.DataTransfer();
            data.Add(Avalonia.Input.DataTransferItem.Create(EffectLibraryViewModel.DragFormat, _show.Effects.Effects.First(e => e.TypeName == effect)));
            var at = on.TranslatePoint(new Point(on.Bounds.Width / 2, on.Bounds.Height / 2), window)!.Value;
            foreach (var step in new[] { Avalonia.Input.Raw.RawDragEventType.DragEnter, Avalonia.Input.Raw.RawDragEventType.DragOver, Avalonia.Input.Raw.RawDragEventType.Drop })
                window.DragDrop(at, step, data, Avalonia.Input.DragDropEffects.Copy);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_stored_value_outside_the_range_is_shown_inside_it_and_left_as_stored()
    {
        var design = GlowDesign();
        design.Params.Add(new DesignParam { Name = "width", Max = 4 });
        design.Params.Add(new DesignParam { Name = "depth", Min = 1, Max = 4 });
        var use = new DesignedEffectInstance { DefinitionId = design.Id };
        use.Params["speed"] = new ConstantParam(9);
        use.Params["width"] = new KeyframeParam([new Keyframe(0, -2), new Keyframe(1, 9, Easing.Hold)]);
        use.Params["depth"] = new MusicParam(MusicInput.Bass, 0, 9);
        _doc.Show.Timelines.Insert(0, new Timeline { Name = "Song", Length = 10, Tracks = [new Track { Name = "Track 1", Clips = [new Clip { Duration = 2, Content = use }] }] });
        _show.Entered();
        _show.Timeline.Select(_show.Timeline.Clips.Single());
        var shown = _show.Timeline.Editor!.Params;
        Assert.Equal((4d, 0d, 4d), (shown[0].Value, shown[0].Min, shown[0].Max));
        Assert.Equal([(0d, 0d, Easing.Linear), (50d, 4d, Easing.Hold)], shown[1].Keys.Select(k => (k.Time, k.Value, k.Easing)));
        Assert.Equal((MusicInput.Bass, 1d, 4d), (shown[2].Input, shown[2].MusicMin, shown[2].MusicMax));

        // Looking at it changed nothing: the show holds what it held, and there is nothing to undo or save.
        Assert.Equal(new ConstantParam(9), use.Params["speed"]);
        Assert.Equal([new Keyframe(0, -2), new Keyframe(1, 9, Easing.Hold)], ((KeyframeParam)use.Params["width"]).Keys);
        Assert.Equal(new MusicParam(MusicInput.Bass, 0, 9), use.Params["depth"]);
        Assert.False(_show.Timeline.CanUndo);
        Assert.False(_doc.IsDirty);
    }

    [AvaloniaFact]
    public void A_parameter_of_a_use_in_a_group_is_exposed_and_overridden_from_the_designs_default()
    {
        var design = new DesignedEffect
        {
            Name = "Shine",
            Params = [new DesignParam { Name = "amount", Default = 0.5f }, new DesignParam { Name = "tint", Type = DesignParamType.Color }],
            Layers = [new Layer { Content = new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "amount", Channel2 = "0", Channel3 = "0" } }],
        };
        _doc.Show.Designs.Add(design);
        _show.Entered();
        var timeline = _show.Timeline;
        timeline.SelectedEffect = design.ToInfo();
        timeline.AddClipCommand.Execute(null);
        timeline.GroupSelectionCommand.Execute(null);
        var copy = Assert.IsType<GroupInstanceEffect>(timeline.Clips.Single().Clip.Content);

        timeline.EditGroupCommand.Execute(null);
        timeline.Select(timeline.Clips.Single());
        var use = Assert.IsType<DesignedEffectInstance>(timeline.SelectedClip!.Clip.Content);
        Assert.Empty(use.Params); // the use has no value of its own
        Assert.Equal(["amount"], timeline.ExposableParams); // the design's numbers
        timeline.ExposeCommand.Execute(null);
        Assert.Equal("Shine amount", Assert.Single(timeline.Exposed).Name);
        timeline.CloseGroupCommand.Execute(null);

        timeline.Select(timeline.Clips.Single());
        var over = Assert.Single(timeline.Overrides);
        over.IsOverridden = true; // starts from what the group shows: the design's default
        Assert.Equal(0.5, over.Param!.Value);
        Assert.Equal(new ConstantParam(0.5f), copy.Overrides["Shine amount"]);
        Assert.Null(_show.Notice);
        Assert.Equal(0.5f, Red(), 3);
        over.Param.Value = 1;
        Assert.Equal(1f, Red(), 3);
        Assert.Empty(use.Params); // the group's use is as it was

        float Red()
        {
            var output = new Rgb[Leds];
            new ShowRenderer(_doc.Show, LedGeometry.From(_ws.LoadInstallation("a"))).RenderTimeline(_doc.Show.Timelines[0], 0.5, MusicFrame.Silent, output);
            return output[0].R;
        }
    }

    [AvaloniaFact]
    public void The_property_panel_of_a_use_lists_its_parameters()
    {
        var design = GlowDesign();
        var layer = new LayerViewModel(new Layer { Content = new DesignedEffectInstance { DefinitionId = design.Id } }, Context());
        var window = new Window { Width = 420, Height = 700, Content = new LayerEditorView { DataContext = layer } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var section = window.GetVisualDescendants().OfType<Expander>().Single(e => e.Name == "DesignSection");
            Assert.True(section.IsVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "Edit effect…" && b.IsEffectivelyVisible);
            var slider = section.GetVisualDescendants().OfType<Slider>().First();
            Assert.Equal((0d, 4d, 0.5), (slider.Minimum, slider.Maximum, slider.SmallChange));
            var box = section.GetVisualDescendants().OfType<TextBox>().First(b => b.Classes.Contains("num"));
            box.Focus();
            box.Text = "1,5";
            Assert.Empty(((DesignedEffectInstance)layer.Layer.Content).Params); // taken when the focus leaves
            section.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "DesignColorBox").Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new ConstantParam(1.5f), layer.Layer.Content.Params["speed"]);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
        window.Close();
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;

    /// <summary>Not a test: draws the effect designer and saves it as a PNG, to look at the layout.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_effect_designer</c>.</summary>
    [AvaloniaFact]
    public async Task Screenshot_of_the_effect_designer()
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshot.");
        string png = TestAppBuilder.ShotPath("2026-12-22-designed-effects", "designer.png");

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
        foreach (string type in (string[])["spiral", "trail"])
        {
            effects.SelectedEffect = Info(type);
            effects.AddLayerCommand.Execute(null);
        }
        effects.SelectedLayer = effects.Layers[0];
        Dispatcher.UIThread.RunJobs();

        _show.OnLights = false;
        await _show.PlayPauseCommand.ExecuteAsync(null);
        await Until(() => _show.Colors != null, "a frame in the view");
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

    /// <summary>Not a test: draws the Show screen with a clip of a designed effect selected, to look at its property panel.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_a_use</c>.</summary>
    [AvaloniaFact]
    public void Screenshot_of_a_use_of_a_designed_effect()
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshot.");
        string png = TestAppBuilder.ShotPath("2026-12-22-designed-effects", "use-panel.png");

        var design = GlowDesign();
        design.Name = "Glowing spiral";
        design.Params.Add(new DesignParam { Name = "width", Label = "Width", Description = "How wide the arm is", Default = 0.3f, Unit = "m" });
        PageViewModel[] pages = [new("Devices", "Setup"), new("Installations", "Setup"), new("Scan"), _show, new("Bake", "Output"), new("Backup", "Output"), new("Settings")];
        var shell = new ShellViewModel(pages, new StartupInfo(), _engine, _doc, settings: _settings);
        var window = new Window { Width = 1400, Height = 860, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();

        _show.Timeline.SelectedEffect = design.ToInfo();
        _show.Timeline.AddClipCommand.Execute(null);
        _show.Timeline.Editor!.Params[0].Value = 1.5;
        _show.Timeline.Editor.Params[1].Kind = ParamKind.Music;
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
        window.Close();
    }
}
