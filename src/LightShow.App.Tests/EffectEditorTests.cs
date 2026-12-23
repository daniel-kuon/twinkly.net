using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Headless;
using LightShow.App.Controls;
using System.Diagnostics;
using System.Numerics;
using LightShow.App.Pages;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class EffectEditorTests : IDisposable
{
    private const int Leds = 8;
    private const double Fps = 4; // 0.25 s a frame: exact in binary, so frame times compare exactly
    private static readonly Rgb Red = new(1, 0, 0), Blue = new(0, 0, 1);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-editor-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly EffectTestViewModel _vm;

    public EffectEditorTests()
    {
        _ws = Workspace.Open(_root);
        // The corners of a box 2 m wide, 4 m high and 1 m deep.
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        inst.Name = "Living room";
        for (int i = 0; i < Leds; i++) inst.Leds[i].Position = new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4);
        _ws.SaveInstallation("a", inst);
        _vm = new EffectTestViewModel(_ws, _settings, new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a()), _time, a => a(), new ShowDocument(_ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a())) { Fps = Fps };
    }

    public void Dispose()
    {
        _vm.StopCommand.ExecuteAsync(null).Wait();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private int Sent => _device.SentFrames.Count + _device.SolidColors.Count;

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for: " + what);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Lets one frame time pass and returns the color of the first LED in the frame it brings.</summary>
    private async Task<Rgb> Step()
    {
        var before = _vm.Colors;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !ReferenceEquals(_vm.Colors, before), "the next frame");
        return _vm.Colors![0];
    }

    private LayerViewModel Add(string effect, Rgb? color = null)
    {
        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == effect);
        _vm.AddLayerCommand.Execute(null);
        var layer = _vm.SelectedLayer!;
        if (color is { } c) (layer.Red, layer.Green, layer.Blue) = (c.R, c.G, c.B);
        return layer;
    }

    private ParamViewModel Param(string name) => _vm.Params.First(p => p.Name == name);
    private static float Stored(LayerViewModel layer, string name) => ((ConstantParam)layer.Layer.Content.Params[name]).Value;

    [Fact]
    public async Task Editing_a_parameter_or_the_color_shows_in_the_next_preview_frame()
    {
        var layer = Add("solid", Rgb.White);
        Assert.Empty(_device.SentFrames);

        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.Equal(Rgb.White, await Step());

        Param("brightness").Value = 0.5;
        Assert.Equal(new Rgb(0.5f, 0.5f, 0.5f), await Step());

        layer.ColorHex = "#FF0000";
        Assert.Equal(new Rgb(0.5f, 0, 0), await Step());

        Param("brightness").Kind = ParamKind.Keyframes; // one key with the value it had
        Assert.IsType<KeyframeParam>(layer.Layer.Content.Params["brightness"]);
        Assert.Equal(new Rgb(0.5f, 0, 0), await Step());
        await Until(() => Sent >= 3, "the frames to reach the lights");

        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task Undo_and_redo_show_in_the_next_frame_of_a_scene_or_a_preview_that_plays()
    {
        _vm.RemoveLayerCommand.Execute(null); // the layer a new show starts with
        var layer = Add("solid", Red);
        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Red, await Step());
        layer.Priority = 1; // something else in between: the color set right after the color would be the same step
        layer.ColorHex = "#0000FF";
        Assert.Equal(Blue, await Step());

        _vm.UndoCommand.Execute(null);
        Assert.Equal(Red, await Step());
        _vm.RedoCommand.Execute(null);
        Assert.Equal(Blue, await Step());

        await _vm.PreviewCommand.ExecuteAsync(null); // looping
        Assert.Equal(Blue, await Step());
        _vm.UndoCommand.Execute(null);
        Assert.Equal(Red, await Step());
        Assert.Equal("#FF0000", _vm.SelectedLayer!.ColorHex);

        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task A_preview_once_gives_way_to_the_scene_and_a_looping_one_runs_until_stopped()
    {
        _vm.RemoveLayerCommand.Execute(null); // the layer a new show starts with
        var red = Add("solid", Red);
        Add("solid", Blue); // on top: the scene shows blue
        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());

        _vm.SelectedLayer = red;
        (_vm.Loop, _vm.PreviewSeconds) = (false, 0.5);
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Red, await Step());
        Assert.Equal(Red, await Step());
        Assert.Equal(Blue, await Step()); // 0.5 s after the preview began
        Assert.True(_vm.IsPlaying);

        _vm.Loop = true;
        await _vm.PreviewCommand.ExecuteAsync(null);
        for (int i = 0; i < 5; i++) Assert.Equal(Red, await Step());
        _vm.StopPreviewCommand.Execute(null);
        Assert.Equal(Blue, await Step());

        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task A_preview_once_with_no_scene_playing_ends_with_the_lights_off()
    {
        Add("solid", Red);
        (_vm.Loop, _vm.PreviewSeconds) = (false, 0.5);
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Red, await Step());
        Assert.Equal(Red, await Step());

        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !_vm.IsPlaying, "the preview to end");
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task A_preview_in_the_3D_view_only_sends_nothing_to_the_lights()
    {
        Add("solid", Red);
        _vm.OnLights = false;
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.Equal(Red, await Step());

        _vm.SelectedLayer!.ColorHex = "#0000FF"; // edits reach that engine too
        Assert.Equal(Blue, await Step());
        await _vm.StopCommand.ExecuteAsync(null);
        Assert.Equal(0, Sent);
        Assert.False(_vm.IsPlaying);
    }

    [Fact]
    public void A_sphere_is_shown_in_the_display_unit_and_stays_stored_in_its_own()
    {
        var layer = Add("sphere");
        var sphere = (SphereEffect)layer.Layer.Content;
        Assert.Equal(CoordinateUnit.Meters, _settings.DisplayUnit);
        Assert.Equal((1.0, 2.0, 0.5, 1.0), (Param("x").Value, Param("y").Value, Param("z").Value, Param("radius").Value)); // radius: 25 % of 4 m
        Assert.Equal("m", Param("x").Unit);
        Assert.Equal("", Param("softness").Unit);

        _settings.DisplayUnit = CoordinateUnit.Percent;
        layer = _vm.SelectedLayer!;
        Assert.Equal((50.0, 50.0, 25.0, "%"), (Param("x").Value, Param("y").Value, Param("radius").Value, Param("x").Unit));
        Assert.Equal((0.5f, 0.25f, CoordinateUnit.Percent), (Stored(layer, "x"), Stored(layer, "radius"), sphere.Unit));

        _settings.DisplayUnit = CoordinateUnit.Meters;
        layer = _vm.SelectedLayer!;
        Param("x").Value = 1.5; // entered in meters, saved in percent
        Assert.Equal((0.75f, CoordinateUnit.Percent), (Stored(layer, "x"), sphere.Unit));

        layer.StoredUnit = CoordinateUnit.Meters; // the sphere stays where it is
        Assert.Equal((1.5f, 2f, 1f, CoordinateUnit.Meters), (Stored(layer, "x"), Stored(layer, "y"), Stored(layer, "radius"), sphere.Unit));
        Assert.Equal(1.5, Param("x").Value);

        Param("softness").Value = 0;
        layer.Shell = true; // a shell without softness would light nothing
        Assert.True(sphere.Shell);
        Assert.Equal(0.05f, Stored(layer, "softness"));
        Param("softness").Value = 0;
        Assert.Equal(0.05, Param("softness").Value);
    }

    [Fact]
    public async Task Masks_limit_a_layer_and_are_edited_in_the_display_unit()
    {
        var layer = Add("solid", Red);
        layer.NewMaskKind = MaskKind.Slice;
        layer.AddMaskCommand.Execute(null);
        var slice = layer.Masks[0];
        Assert.Equal((2.0, 0.8, "m"), (slice.Fields[0].Value, slice.Fields[1].Value, slice.Fields[0].Unit)); // 50 % and 20 % of 4 m up
        slice.Fields[0].Value = 0; // the bottom
        Assert.Equal(new SliceMask(Axis.Y, 0f, 0.2f), layer.Layer.Mask);

        await _vm.PreviewCommand.ExecuteAsync(null);
        await Step();
        Assert.Equal([Red, Red, Rgb.Black, Rgb.Black, Red, Red, Rgb.Black, Rgb.Black], _vm.Colors!);

        layer.NewMaskKind = MaskKind.Capability; // real white LEDs only: this device has none
        layer.AddMaskCommand.Execute(null);
        Assert.Equal(2, Assert.IsType<AllMask>(layer.Layer.Mask).Masks.Count);
        await Step();
        Assert.All(_vm.Colors!, c => Assert.Equal(Rgb.Black, c));

        layer.RemoveMaskCommand.Execute(layer.Masks[1]);
        layer.RemoveMaskCommand.Execute(layer.Masks[0]);
        Assert.Null(layer.Layer.Mask);
        await _vm.StopCommand.ExecuteAsync(null);

        layer.NewMaskKind = MaskKind.Sphere;
        layer.AddMaskCommand.Execute(null);
        Assert.Contains("ellipsoid", layer.Masks[0].Hint);
        layer.Masks[0].Unit = CoordinateUnit.Meters; // same numbers on screen, now saved in meters
        Assert.Equal(new SphereMask(new Vector3(1, 2, 0.5f), 1.2f, CoordinateUnit.Meters), layer.Layer.Mask);
        Assert.Null(layer.Masks[0].Hint);
    }

    [Fact]
    public async Task Moving_a_layer_changes_what_is_drawn_on_top_whatever_the_priorities()
    {
        _vm.RemoveLayerCommand.Execute(null); // the layer a new show starts with
        var red = Add("solid", Red);
        var blue = Add("solid", Blue);
        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());

        _vm.MoveLayerCommand.Execute("-1"); // blue, selected, goes below red
        Assert.Equal([blue, red], _vm.Layers);
        Assert.Equal([blue.Layer, red.Layer], _vm.SelectedScene!.Scene.Layers);
        Assert.Equal(Red, await Step());

        red.Priority = 5; // on top by priority as well
        _vm.SelectedLayer = red;
        _vm.MoveLayerCommand.Execute("-1");
        Assert.Equal((0, 5, 0, 5), (red.Priority, blue.Priority, red.Layer.Priority, blue.Layer.Priority));
        Assert.Equal([red.Layer, blue.Layer], _vm.SelectedScene.Scene.Layers);
        Assert.Equal(Blue, await Step());

        _vm.MoveLayerCommand.Execute("-1"); // already at the bottom
        Assert.Equal(Blue, await Step());
    }

    [Fact]
    public async Task Pressing_play_ends_a_looping_preview()
    {
        _vm.RemoveLayerCommand.Execute(null);
        var red = Add("solid", Red);
        Add("solid", Blue);
        _vm.SelectedLayer = red;
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Red, await Step());

        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());
        _vm.SelectedLayer = _vm.Layers[1];
        _vm.SelectedLayer = red; // no longer followed by a preview
        Assert.Equal(Blue, await Step());
    }

    [Fact]
    public async Task Keyframes_and_a_music_binding_are_saved_with_the_show_and_come_back_when_it_is_opened()
    {
        Add("sparkle");
        var density = Param("density");
        density.Kind = ParamKind.Keyframes;
        density.AddKeyCommand.Execute(null);
        (density.Keys[1].Time, density.Keys[1].Value) = (2.5, 0.75);
        var duration = Param("duration");
        duration.Kind = ParamKind.Music;
        (duration.Input, duration.MusicMin, duration.MusicMax) = (MusicInput.Bass, 0.25, 1.5);
        _vm.ShowName = "moving";
        _vm.SaveShowCommand.Execute(null);

        var saved = _ws.LoadShow("moving").Scenes[0].Layers[^1].Content.Params;
        Assert.Equal([new Keyframe(0, 0.1f), new Keyframe(2.5, 0.75f)], Assert.IsType<KeyframeParam>(saved["density"]).Keys);
        Assert.Equal(new MusicParam(MusicInput.Bass, 0.25f, 1.5f), saved["duration"]);

        await _vm.NewShowCommand.ExecuteAsync(null);
        _vm.SelectedShowName = "moving";
        await _vm.LoadShowCommand.ExecuteAsync(null);
        _vm.SelectedLayer = _vm.Layers[^1];
        Assert.Equal((ParamKind.Keyframes, 2, 2.5, 0.75), (Param("density").Kind, Param("density").Keys.Count, Param("density").Keys[1].Time, Param("density").Keys[1].Value));
        Assert.Equal((ParamKind.Music, MusicInput.Bass, 0.25, 1.5), (Param("duration").Kind, Param("duration").Input, Param("duration").MusicMin, Param("duration").MusicMax));

        Param("density").RemoveKeyCommand.Execute(Param("density").Keys[0]);
        Assert.Equal([new Keyframe(2.5, 0.75f)], ((KeyframeParam)_vm.SelectedLayer.Layer.Content.Params["density"]).Keys);
    }

    [Fact]
    public void A_shell_keeps_its_softness_above_zero_for_keyframes_and_music_too()
    {
        var layer = Add("sphere");
        var softness = Param("softness");
        softness.Value = 0;
        softness.Kind = ParamKind.Keyframes; // one key at 0
        softness.AddKeyCommand.Execute(null);
        softness.Keys[1].Value = 0.5;

        layer.Shell = true;
        Assert.Equal([new Keyframe(0, 0.05f), new Keyframe(1, 0.5f)], ((KeyframeParam)layer.Layer.Content.Params["softness"]).Keys);
        softness.Keys[1].Value = -1;
        Assert.Equal(0.05, softness.Keys[1].Value);

        softness.Kind = ParamKind.Music;
        (softness.MusicMin, softness.MusicMax) = (0, 0.01);
        Assert.Equal(new MusicParam(MusicInput.Bass, 0.05f, 0.05f), layer.Layer.Content.Params["softness"]);

        layer.Shell = false;
        softness.MusicMin = 0;
        Assert.Equal(new MusicParam(MusicInput.Bass, 0f, 0.05f), layer.Layer.Content.Params["softness"]);
    }

    [Fact]
    public void The_axis_of_a_sweep_and_the_center_of_a_pulse_are_edited_in_the_display_unit()
    {
        var sweep = Add("planeSweep");
        Assert.True(sweep.HasAxis);
        sweep.Axis = Axis.X;
        Assert.Equal(Axis.X, ((PlaneSweep)sweep.Layer.Content).Axis);

        Add("sphere");
        var sphereX = (Param("x").Value, Param("x").Unit, Param("x").Min, Param("x").Max);
        Assert.Equal((1.0, "m", 0.0, 2.0), sphereX); // 50 % of 2 m

        foreach (string effect in new[] { "spherePulse", "ripples", "beatBurst" })
        {
            var layer = Add(effect);
            Assert.False(layer.HasAxis);
            Assert.False(layer.HasUnit); // always saved in percent
            Assert.Equal(sphereX, (Param("x").Value, Param("x").Unit, Param("x").Min, Param("x").Max));
            Assert.All(_vm.Params, p => Assert.Equal(p.Name is "x" or "y" or "z" ? "m" : "", p.Unit));
            Param("x").Value = 0.5;
            Param("z").Value = 1;
            Assert.Equal((0.25f, 1f), (Stored(layer, "x"), Stored(layer, "z")));
            Assert.Equal(effect == "ripples" ? 1f : 0.5f, Stored(layer, "y")); // untouched
        }

        // A center that moves stays as it is and can be edited.
        var moving = _vm.SelectedLayer!;
        moving.Layer.Content.Params["y"] = new KeyframeParam([new Keyframe(0, 0f), new Keyframe(2, 1f, Easing.EaseOut)]);
        moving = new LayerViewModel(moving.Layer, new EditorContext(_settings, a => a()) { Geometry = LedGeometry.From(_ws.LoadInstallation("a")) });
        var y = moving.Params.First(p => p.Name == "y");
        Assert.Equal((ParamKind.Keyframes, 0.0, 4.0, Easing.EaseOut), (y.Kind, y.Keys[0].Value, y.Keys[1].Value, y.Keys[1].Easing));

        _settings.DisplayUnit = CoordinateUnit.Percent;
        Assert.Equal((25.0, "%"), (Param("x").Value, Param("x").Unit));
    }

    [Fact]
    public void A_formula_is_a_kind_of_parameter_and_says_what_is_wrong_with_it()
    {
        var layer = Add("sparkle");
        var density = Param("density");
        Assert.Contains(ParamKind.Formula, density.Kinds);
        density.Value = 0.25;
        density.Kind = ParamKind.Formula;
        Assert.True(density.IsFormula);
        Assert.Equal("0.25", density.Formula); // starts as the constant
        Assert.Equal(new ExpressionParam("0.25"), layer.Layer.Content.Params["density"]);

        density.Formula = "0.5 + 0.5 * sin(t)";
        Assert.Null(density.FormulaError);
        Assert.Equal(new ExpressionParam("0.5 + 0.5 * sin(t)"), layer.Layer.Content.Params["density"]);

        density.Formula = "1 +";
        Assert.NotNull(density.FormulaError);
        Assert.Equal(new ExpressionParam("1 +"), layer.Layer.Content.Params["density"]); // kept as written
        density.Formula = "nothing * 2";
        Assert.NotNull(density.FormulaError);

        var again = new LayerViewModel(layer.Layer, new EditorContext(_settings, a => a())).Params.First(p => p.Name == "density");
        Assert.Equal((ParamKind.Formula, "nothing * 2"), (again.Kind, again.Formula));
        Assert.Equal(density.FormulaError, again.FormulaError);
        again.Formula = "bass";
        Assert.Null(again.FormulaError);

        // A position's formula gives the saved value, so it starts as that: 1 m is half of the 2 m.
        Add("ripples");
        Param("x").Kind = ParamKind.Formula;
        Assert.Equal("0.5", Param("x").Formula);
    }

    [Fact]
    public void A_loaded_formula_starts_a_constant_or_keys_from_what_it_gives_at_the_start()
    {
        var layer = Add("ripples");
        var p = layer.Layer.Content.Params;
        ParamViewModel Load(string name, string formula)
        {
            p[name] = new ExpressionParam(formula);
            var ctx = new EditorContext(_settings, a => a()) { Geometry = LedGeometry.From(_ws.LoadInstallation("a")) };
            return new LayerViewModel(layer.Layer, ctx).Params.First(x => x.Name == name);
        }

        var x = Load("x", "0.75 + 0.1 * sin(t) + bass"); // 0.75 of 2 m at the start, in silence
        Assert.Equal((1.5, 0.0, 2.0), (x.Value, x.Min, x.Max));
        x.Kind = ParamKind.Constant;
        Assert.Equal(new ConstantParam(0.75f), p["x"]);

        x = Load("x", "3 + t"); // outside the installation: the slider reaches it
        Assert.Equal((6.0, 6.0), (x.Value, x.Max));
        x.Kind = ParamKind.Keyframes;
        Assert.Equal([new Keyframe(0, 3f)], ((KeyframeParam)p["x"]).Keys);

        // Broken, or no number: what a new effect has there (ripples start at the top).
        foreach (string broken in new[] { "1 +", "1 / 0" })
        {
            var y = Load("y", broken);
            Assert.Equal(4.0, y.Value);
            y.Kind = ParamKind.Constant;
            Assert.Equal(new ConstantParam(1f), p["y"]);
        }

        var balls = Add("balls");
        balls.AddBallCommand.Execute(null);
        balls.Layer.Content.Params["2.radius"] = new ExpressionParam("oops(");
        var radius = new LayerViewModel(balls.Layer, new EditorContext(_settings, a => a())).Balls[1].Params.First(b => b.Label == "Radius");
        radius.Kind = ParamKind.Constant;
        Assert.Equal(new ConstantParam(0.2f), balls.Layer.Content.Params["2.radius"]);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void A_value_from_outside_the_sliders_range_is_kept_exactly_once_the_slider_shows_it()
    {
        var layer = Add("ripples");
        var x = Param("x");
        var window = new Avalonia.Controls.Window { Width = 400, Height = 300, Content = new ParamEditorView { DataContext = x } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var slider = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Slider>());
        Assert.Equal((0.0, 2.0, 1.0), (slider.Minimum, slider.Maximum, slider.Value));

        Assert.True(x.SetAt(0, 1.7f)); // 3.4 m, beyond the 2 m
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.7f, Stored(layer, "x"));
        Assert.Equal((3.4, 3.4, 3.4, 3.4), (x.Value, x.Max, slider.Maximum, slider.Value));

        Assert.True(x.SetAt(0, -0.123456789f)); // and not rounded as it is shown
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(-0.123456789f, Stored(layer, "x"));
        Assert.Equal((x.Value, x.Value), (x.Min, slider.Value));
        Assert.True(x.SetAt(5, -0.123456789f)); // the same again
        Assert.Equal(-0.123456789f, Stored(layer, "x"));

        x.Value = 9; // typed into the box
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal((9.0, 4.5f), (x.Value, Stored(layer, "x")));
        window.Close();
    }

    [Fact]
    public void SetAt_puts_keys_in_time_order_whatever_order_they_were_typed_in()
    {
        var layer = Add("ripples");
        var x = Param("x");
        x.Kind = ParamKind.Keyframes; // at 0
        x.AddKeyCommand.Execute(null); // at 1
        x.AddKeyCommand.Execute(null); // at 2
        x.Keys[1].Time = 5;
        x.Keys[1].Easing = Easing.Hold;
        Assert.Equal([0.0, 5.0, 2.0], x.Keys.Select(k => k.Time));

        Assert.True(x.SetAt(3, 1f));
        Assert.Equal([0.0, 2.0, 3.0, 5.0], x.Keys.Select(k => k.Time));
        Assert.Equal([new Keyframe(0, 0.5f), new Keyframe(2, 0.5f), new Keyframe(3, 1f), new Keyframe(5, 0.5f, Easing.Hold)], ((KeyframeParam)layer.Layer.Content.Params["x"]).Keys);
        Assert.True(x.SetAt(5, 0f)); // an existing key: nothing moves
        Assert.Equal([0.0, 2.0, 3.0, 5.0], x.Keys.Select(k => k.Time));
        Assert.Equal(0.0, x.Keys[3].Value);
    }

    [Fact]
    public void Changing_the_unit_of_many_balls_is_one_change_to_the_show()
    {
        var content = new Balls();
        for (int k = 2; k <= 5; k++) content.AddBall(Blue);
        int edits = 0;
        var ctx = new EditorContext(_settings, a => { edits++; a(); }) { Geometry = LedGeometry.From(_ws.LoadInstallation("a")) };
        var layer = new LayerViewModel(new Layer { Content = content }, ctx);
        Assert.Equal(0, edits);

        layer.StoredUnit = CoordinateUnit.Meters;
        Assert.Equal(1, edits);
        Assert.Equal(CoordinateUnit.Meters, content.Unit);
        Assert.Equal((new ConstantParam(2f), new ConstantParam(0.8f)), (content.Params["3.y"], content.Params["5.radius"])); // half of the 4 m height, a fifth of the longest side
    }

    [Fact]
    public void A_key_carries_how_the_value_gets_to_the_next_one()
    {
        Assert.Equal(["Hard cut", "Linear", "Ease in", "Ease out", "Ease in-out"], KeyframeViewModel.Easings.Select(KeyframeViewModel.Label));

        var layer = Add("sparkle");
        var density = Param("density");
        density.Kind = ParamKind.Keyframes;
        density.AddKeyCommand.Execute(null);
        Assert.Equal(Easing.Linear, density.Keys[0].Easing);
        density.Keys[0].Easing = Easing.Hold;
        density.Keys[1].Easing = Easing.EaseInOut;
        Assert.Equal([new Keyframe(0, 0.1f, Easing.Hold), new Keyframe(1, 0.1f, Easing.EaseInOut)], ((KeyframeParam)layer.Layer.Content.Params["density"]).Keys);

        var again = new LayerViewModel(layer.Layer, new EditorContext(_settings, a => a())).Params.First(p => p.Name == "density");
        Assert.Equal([Easing.Hold, Easing.EaseInOut], again.Keys.Select(k => k.Easing));
    }

    [Fact]
    public void Balls_are_added_and_removed_each_with_its_color_and_parameters()
    {
        var layer = Add("balls");
        var balls = (Balls)layer.Layer.Content;
        Assert.True(layer.IsBalls);
        Assert.True(layer.HasUnit);
        Assert.Empty(layer.Params); // all of them belong to a ball
        var first = Assert.Single(layer.Balls);
        Assert.Equal("Ball 1", first.Title);
        Assert.Equal(Balls.ParamNames.Select(ParamViewModel.Humanize), first.Params.Select(p => p.Label));
        Assert.Equal(Balls.ParamNames.Select(n => "1." + n), first.Params.Select(p => p.Name));
        Assert.False(layer.RemoveBallCommand.CanExecute(first)); // one stays

        // Shown in the display unit like a sphere: 50 % of 2 m, 20 % of the longest side (4 m).
        ParamViewModel Of(int k, string name) => layer.Balls[k - 1].Params.First(p => p.Label == ParamViewModel.Humanize(name));
        Assert.Equal((1.0, "m", 0.8, "m", 0.0, "m", ""), (Of(1, "x").Value, Of(1, "x").Unit, Of(1, "radius").Value, Of(1, "radius").Unit, Of(1, "inner").Value, Of(1, "inner").Unit, Of(1, "softness").Unit));
        Of(1, "x").Value = 0.5;
        Assert.Equal(0.25f, Stored(layer, "1.x"));
        layer.StoredUnit = CoordinateUnit.Meters; // stays where it is
        Assert.Equal(CoordinateUnit.Meters, balls.Unit);
        Assert.Equal((0.5f, 0.8f, 0.2f), (Stored(layer, "1.x"), Stored(layer, "1.radius"), Stored(layer, "1.softness")));
        Assert.Equal(0.5, Of(1, "x").Value);

        layer.AddBallCommand.Execute(null);
        Assert.Equal(2, balls.Colors.Count);
        Assert.Equal(2, layer.Balls.Count);
        Assert.Equal(14, balls.Params.Count);
        Assert.NotEqual(balls.Colors[0], balls.Colors[1]);
        Assert.Equal("#FFFFFF", layer.Balls[0].ColorHex);
        layer.Balls[1].ColorHex = "#0000FF";
        Assert.Equal(Blue, balls.Colors[1]);
        layer.Balls[1].Green = 1;
        Assert.Equal(new Rgb(0, 1, 1), balls.Colors[1]);
        Of(2, "radius").Value = 2;
        Assert.Equal(2f, Stored(layer, "2.radius"));

        Assert.True(layer.RemoveBallCommand.CanExecute(layer.Balls[0]));
        layer.RemoveBallCommand.Execute(layer.Balls[0]); // the second becomes the first
        Assert.Equal([new Rgb(0, 1, 1)], balls.Colors);
        Assert.Equal(7, balls.Params.Count);
        Assert.Equal((2f, 2.0, "Ball 1"), (Stored(layer, "1.radius"), Of(1, "radius").Value, layer.Balls.Single().Title));
        Assert.False(layer.RemoveBallCommand.CanExecute(layer.Balls[0]));

        while (layer.AddBallCommand.CanExecute(null)) layer.AddBallCommand.Execute(null);
        Assert.Equal((Balls.MaxBalls, Balls.MaxBalls), (balls.Colors.Count, layer.Balls.Count));
        layer.RemoveBallCommand.Execute(null); // without a ball: the last one
        Assert.Equal(Balls.MaxBalls - 1, balls.Colors.Count);
        Assert.True(layer.AddBallCommand.CanExecute(null));
    }

    [Fact]
    public void SetAt_sets_a_constant_or_a_key_and_leaves_formulas_and_music_alone()
    {
        var layer = Add("ripples");
        var x = Param("x");
        Assert.True(x.SetAt(3, 0.25f)); // the saved value: a quarter of the 2 m
        Assert.Equal((0.5, 0.25f), (x.Value, Stored(layer, "x")));

        x.Kind = ParamKind.Keyframes; // one key at 0
        Assert.True(x.SetAt(2, 1f));
        Assert.True(x.SetAt(1, 0.5f)); // goes between
        Assert.Equal([new Keyframe(0, 0.25f), new Keyframe(1, 0.5f), new Keyframe(2, 1f)], ((KeyframeParam)layer.Layer.Content.Params["x"]).Keys);
        Assert.Equal([0.0, 1.0, 2.0], x.Keys.Select(k => k.Time));
        x.Keys[1].Easing = Easing.EaseIn;
        Assert.True(x.SetAt(1.0005, 0.75f)); // that key, not a new one
        Assert.True(x.SetAt(0, 0f));
        Assert.Equal([new Keyframe(0, 0f), new Keyframe(1, 0.75f, Easing.EaseIn), new Keyframe(2, 1f)], ((KeyframeParam)layer.Layer.Content.Params["x"]).Keys);

        x.Kind = ParamKind.Formula;
        x.Formula = "0.5 + 0.2 * sin(t)";
        Assert.False(x.SetAt(1, 0.1f));
        Assert.Equal(new ExpressionParam("0.5 + 0.2 * sin(t)"), layer.Layer.Content.Params["x"]);

        x.Kind = ParamKind.Music;
        var music = layer.Layer.Content.Params["x"];
        Assert.False(x.SetAt(1, 0.1f));
        Assert.Equal(music, layer.Layer.Content.Params["x"]);
    }

    [Fact]
    public void The_notice_follows_mask_edits()
    {
        var layer = Add("solid");
        Assert.Null(_vm.Notice);
        layer.NewMaskKind = MaskKind.DeviceGroup; // the installation has no groups
        layer.AddMaskCommand.Execute(null);
        Assert.Contains("no device group", _vm.Notice);
        layer.RemoveMaskCommand.Execute(layer.Masks[0]);
        Assert.Null(_vm.Notice);
    }

    [Fact]
    public async Task An_expression_that_does_not_compile_shows_its_error_and_the_show_still_saves_and_opens()
    {
        var layer = Add("expression");
        Assert.Null(layer.Error1);

        layer.Channel1 = "sin(";
        Assert.NotNull(layer.Error1);
        Assert.Null(layer.Error2);

        _vm.ShowName = "broken";
        _vm.SaveShowCommand.Execute(null);
        Assert.Equal("Saved 'broken'.", _vm.Status);

        await _vm.NewShowCommand.ExecuteAsync(null);
        _vm.SelectedShowName = "broken";
        await _vm.LoadShowCommand.ExecuteAsync(null);
        Assert.Equal("Opened 'broken'.", _vm.Status);
        _vm.SelectedLayer = _vm.Layers[^1];
        Assert.Equal("sin(", _vm.SelectedLayer.Channel1);
        Assert.NotNull(_vm.SelectedLayer.Error1);

        _vm.SelectedLayer.Channel1 = "sin(t)";
        Assert.Null(_vm.SelectedLayer.Error1);
    }

    [Fact]
    public async Task Opening_a_show_made_for_other_devices_lists_them_and_plays_on_the_ones_that_are_there()
    {
        var registry = new DeviceRegistry();
        registry.AddOrUpdate(new DeviceInfo("ghost1", "virtual", "x", "Garland", 50, ColorFormat.Rgb));
        _ws.SaveRegistry(registry);
        var group = new GroupDefinition { Name = "Burst", Length = 1 };
        var copy = new GroupInstanceEffect { DefinitionId = group.Id };
        copy.Overrides["tint"] = new ConstantParam(1);
        _ws.SaveShow("other", new Show
        {
            Groups = [group],
            Scenes =
            [
                new Scene
                {
                    Name = "Elsewhere",
                    Layers =
                    [
                        new Layer { Content = new Solid { Color = Red }, Mask = new DeviceSetMask(["dev", "ghost1"]) },
                        new Layer { Content = new Solid(), Mask = new AllMask([new ChainRangeMask("ghost2", 0, 5), new DeviceGroupMask("left")]) },
                        new Layer { Content = copy },
                    ],
                },
            ],
        });
        _vm.Refresh();
        Assert.Null(_vm.Notice);

        _vm.SelectedShowName = "other";
        await _vm.LoadShowCommand.ExecuteAsync(null);

        Assert.Equal("Opened 'other'.", _vm.Status);
        Assert.Contains("not in 'Living room': Garland, ghost2.", _vm.Notice);
        Assert.Contains("no device group 'left'", _vm.Notice);
        Assert.Contains("'Burst' has no adjustable parameter 'tint'", _vm.Notice);
        Assert.Contains(_vm.Layers[0].Masks[0].Devices!, d => d.IsOn && d.Option.Name == "ghost1 (not in this installation)");
        Assert.Contains(_vm.Layers[0].Masks[0].Devices!, d => d.IsOn && d.Option.Name == "Tree");
        Assert.NotNull(_vm.Layers[1].Masks[1].Hint);

        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.Equal(Red, await Step()); // the device that is here plays; the layer for the missing one draws nothing
    }

    /// <summary>Previews a sphere, then a sparkle, on a real device for 4 s each. Skipped unless LIGHTSHOW_TWINKLY_IP is set.
    /// Leaves the device off.</summary>
    [Fact]
    public async Task Hardware_previews_a_sphere_and_a_sparkle_and_leaves_the_lights_off()
    {
        string? ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
        Assert.SkipWhen(string.IsNullOrEmpty(ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        await using var session = new DeviceSession((_, address) => new Twinkly.TwinklyDevice(address, http));
        var device = await session.ConnectAsync("twinkly", ip!, ct: TestContext.Current.CancellationToken);
        var inst = Installation.CreateUnscanned([new DeviceInfo(device.Id, "twinkly", ip!, device.Name, device.PixelCount, device.ColorFormat)]);
        for (int i = 0; i < inst.Leds.Count; i++) inst.Leds[i].Position = new Vector3(0, 2f * i / inst.Leds.Count, 0); // a line 2 m up
        _ws.SaveInstallation("hw", inst);
        var engine = new OutputEngine(session, post: a => a());
        var vm = new EffectTestViewModel(_ws, new AppSettings { LastInstallationId = "hw" }, engine, post: a => a(), document: new ShowDocument(_ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a()));
        string report = "";

        foreach (string effect in new[] { "sphere", "sparkle" })
        {
            vm.SelectedEffect = vm.Effects.First(e => e.TypeName == effect);
            vm.AddLayerCommand.Execute(null); // selects it; a running preview follows the selection
            if (!vm.IsPlaying) await vm.PreviewCommand.ExecuteAsync(null);
            Assert.True(vm.IsPlaying, vm.Status);
            await Task.Delay(4000, TestContext.Current.CancellationToken);
            var output = engine.Outputs!.Values.Single();
            report += $"{effect}: sent {output.FramesSent}, dropped {output.FramesDropped}, errors {output.ErrorCount}, lit {vm.Colors!.Count(c => c != Rgb.Black)} of {vm.Colors!.Count}; ";
            Assert.Equal(0, output.ErrorCount);
        }
        await vm.StopCommand.ExecuteAsync(null);

        TestContext.Current.TestOutputHelper?.WriteLine($"{device.Name}: {device.PixelCount} LEDs; {report}{vm.Status}");
        Assert.Equal("Stopped. The lights are off.", vm.Status);
        Assert.False(vm.IsPlaying);
    }

    [Theory, InlineData("radius", "Radius"), InlineData("innerRadius", "Inner radius"), InlineData("color_speed", "Color speed"), InlineData("x", "X"), InlineData("Z", "Z")]
    public void Parameter_keys_become_labels(string key, string label) => Assert.Equal(label, ParamViewModel.Humanize(key));

    [Fact]
    public void A_parameter_without_a_label_is_shown_by_its_readable_key_and_keeps_the_help_of_the_key()
    {
        var param = new ParamViewModel("colorSpeed", new ConstantParam(1), _ => { });
        Assert.Equal("Color speed", param.Label);
        Assert.Equal(ParamHelp.For("colorSpeed"), param.Help);
        Assert.NotNull(param.Help);
    }

    [Fact]
    public void Expression_channels_are_labelled_by_mode()
    {
        var layer = Add("expression");
        layer.Mode = ExpressionMode.Rgb;
        Assert.Equal(("Red", "Green", "Blue"), (layer.Channel1Label, layer.Channel2Label, layer.Channel3Label));
        var raised = new List<string?>();
        layer.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        layer.Mode = ExpressionMode.Hsv;
        Assert.Equal(("Hue", "Saturation", "Brightness"), (layer.Channel1Label, layer.Channel2Label, layer.Channel3Label));
        Assert.Contains(nameof(LayerViewModel.Channel1Label), raised);
        Assert.Contains(nameof(LayerViewModel.Channel3Label), raised);
        Assert.Equal(("RGB", "HSV"), (LayerViewModel.ModeText.Convert(ExpressionMode.Rgb, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture),
            LayerViewModel.ModeText.Convert(ExpressionMode.Hsv, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void The_priority_shows_only_when_it_is_not_zero()
    {
        var layer = Add("solid");
        Assert.Equal("", layer.PriorityText);
        layer.Priority = 3;
        Assert.Equal("priority 3", layer.PriorityText);
    }

    [Fact]
    public async Task A_base_expression_feeds_the_channels_and_its_error_is_shown()
    {
        var layer = Add("expression");
        var effect = (ExpressionEffect)layer.Layer.Content;
        Assert.Equal("", layer.Base);
        Assert.Null(layer.BaseError);
        (layer.Mode, layer.Channel1, layer.Channel2, layer.Channel3) = (ExpressionMode.Rgb, "b", "b / 2", "frac(b + 0.5)");

        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Rgb.Black with { B = 0.5f }, await Step()); // no base: b is 0

        var errors = new List<string?>();
        layer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LayerViewModel.BaseError)) errors.Add(layer.BaseError);
        };
        layer.Base = "0.25";
        Assert.Equal("0.25", effect.Base);
        Assert.Equal(new Rgb(0.25f, 0.125f, 0.75f), await Step());

        layer.Base = "0.25 +";
        Assert.EndsWith("at position 6.", layer.BaseError);
        Assert.Equal("0.25 +", effect.Base); // kept as written
        Assert.Equal(Rgb.Black with { B = 0.5f }, await Step()); // a broken base counts as 0

        layer.Base = "";
        Assert.Null(effect.Base);
        Assert.Equal(3, errors.Count);
        Assert.Null(errors[^1]);

        // Saved and opened again, the base is still there.
        layer.Base = "h";
        _vm.ShowName = "Based";
        await _vm.SaveShowCommand.ExecuteAsync(null);
        var saved = _ws.LoadShow("Based").Scenes[0].Layers[^1];
        Assert.Equal("h", ((ExpressionEffect)saved.Content).Base);
    }

    [Fact]
    public async Task A_layer_shown_as_white_light_loses_its_color_on_the_lights()
    {
        var layer = Add("solid", Red);
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Red, await Step());

        layer.WhiteLight = true;
        Assert.True(layer.Layer.WhiteLight);
        Assert.Equal(Rgb.White, await Step());

        _vm.ShowName = "White";
        await _vm.SaveShowCommand.ExecuteAsync(null);
        Assert.True(_ws.LoadShow("White").Scenes[0].Layers[^1].WhiteLight);
        Assert.True(new LayerViewModel(layer.Layer, new EditorContext(_settings, a => a())).WhiteLight);
    }

    [Fact]
    public void A_double_click_in_the_effect_list_adds_the_effect_as_a_layer()
    {
        int layers = _vm.Layers.Count;
        _vm.Library.Search = "garland";
        _vm.Library.Activate(_vm.Library.Items.Single());
        Assert.Equal(layers + 1, _vm.Layers.Count);
        Assert.IsType<Spiral>(_vm.SelectedLayer!.Layer.Content);
        Assert.Equal("spiral", _vm.SelectedEffect.TypeName);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_editor_renders_and_showing_it_changes_no_stored_value()
    {
        _settings.DisplayUnit = CoordinateUnit.Percent; // sliders up to 100
        var shell = TestShell.Create(_ws, _settings);
        var vm = shell.ShowPage!.Effects;
        vm.SelectedEffect = vm.Effects.First(e => e.TypeName == "sphere");
        vm.AddLayerCommand.Execute(null);
        vm.SelectedLayer!.NewMaskKind = MaskKind.Box;
        vm.SelectedLayer.AddMaskCommand.Execute(null);
        string before = System.Text.Json.JsonSerializer.Serialize(vm.SelectedLayer.Layer.Content.Params);
        var window = new Avalonia.Controls.Window { Width = 1300, Height = 800, Content = new Views.MainView { DataContext = shell } };
        window.Show();

        shell.NavigateCommand.Execute("Show");
        shell.ShowPage.EditedScene = vm.SelectedScene;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        _settings.DisplayUnit = CoordinateUnit.Meters;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ShowView>());
        Assert.True(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<Avalonia.Controls.Slider>().Count(s => s.IsEffectivelyVisible) >= 9);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(vm.SelectedLayer!.Layer.Content.Params));
        Assert.Equal(new BoxMask(Vector3.Zero, Vector3.One), vm.SelectedLayer.Layer.Mask);
        Assert.Equal(CoordinateUnit.Percent, ((SphereEffect)vm.SelectedLayer.Layer.Content).Unit);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_editor_shows_balls_keys_with_easing_and_a_formula()
    {
        var shell = TestShell.Create(_ws, _settings);
        var vm = shell.ShowPage!.Effects;
        vm.SelectedEffect = vm.Effects.First(e => e.TypeName == "balls");
        vm.AddLayerCommand.Execute(null);
        var layer = vm.SelectedLayer!;
        layer.AddBallCommand.Execute(null);
        var x = layer.Balls[0].Params[0];
        x.Kind = ParamKind.Keyframes;
        x.AddKeyCommand.Execute(null);
        x.Keys[0].Easing = Easing.EaseOut;
        x.KeysOpen = true;
        layer.Balls[1].Params[1].Kind = ParamKind.Formula;
        layer.Balls[1].Params[1].Formula = "1 +";
        string before = System.Text.Json.JsonSerializer.Serialize(layer.Layer.Content, EffectJson.Options);
        var window = new Avalonia.Controls.Window { Width = 1300, Height = 2000, Content = new Views.MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        shell.ShowPage.EditedScene = vm.SelectedScene;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ShowView>());
        var all = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).ToList();
        Assert.Equal(14, all.OfType<ParamEditorView>().Count(e => e.IsEffectivelyVisible));
        var texts = all.OfType<Avalonia.Controls.TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("Ball 2", texts);
        Assert.Contains("Ease out", texts); // the first key's choice
        Assert.Contains(layer.Balls[1].Params[1].FormulaError, texts);
        var buttons = all.OfType<Avalonia.Controls.Button>().Where(b => b.IsEffectivelyVisible).Select(b => b.Content as string).ToList();
        Assert.Contains("Add ball", buttons);
        Assert.Equal(2, buttons.Count(b => b == "Remove ball"));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(vm.SelectedLayer!.Layer.Content, EffectJson.Options)); // showing it stores nothing
        Assert.Equal(Easing.EaseOut, x.Keys[0].Easing);
        SectionMemory.Forget();
    }

    // ---- Placing on the view ----

    /// <summary>A whole drag in one step, as a click on the wall gives it.</summary>
    private void Drag(Vector3 meters, int index = 0) => _vm.MoveHandleCommand.Execute(new HandleDrag(index, meters, true, true));

    [Fact]
    public void A_position_shows_as_a_handle_and_dragging_it_sets_x_y_and_z()
    {
        Add("solid");
        Assert.Null(_vm.Handles); // nothing to place
        var layer = Add("ripples"); // x 0.5, y 1, z 0.5 of the 2 x 4 x 1 m
        var handle = Assert.Single(_vm.Handles!);
        Assert.Equal((new Vector3(1, 4, 0.5f), "Center"), (handle.Position, handle.Label));
        Assert.False(_vm.IsFlat);

        Drag(new Vector3(0.5f, 1f, 0.25f));
        Assert.Equal((0.25f, 0.25f, 0.25f), (Stored(layer, "x"), Stored(layer, "y"), Stored(layer, "z")));
        Assert.Equal(new Vector3(0.5f, 1f, 0.25f), _vm.Handles![0].Position);
        Assert.Equal(0.5, Param("x").Value); // the editor shows it, in meters

        // The handle follows the parameter when that is edited, and the selection.
        Param("y").Value = 2;
        Assert.Equal(2f, _vm.Handles![0].Position.Y);
        _vm.SelectedLayer = _vm.Layers[0];
        Assert.Null(_vm.Handles);
    }

    [Theory]
    [InlineData("spherePulse")]
    [InlineData("beatBurst")]
    [InlineData("sphere")]
    public void Effects_with_a_center_have_a_handle(string effect)
    {
        var layer = Add(effect); // all start in the middle
        Assert.Equal(new Vector3(1, 2, 0.5f), Assert.Single(_vm.Handles!).Position);
        Drag(new Vector3(2, 4, 1));
        Assert.Equal((1f, 1f, 1f), (Stored(layer, "x"), Stored(layer, "y"), Stored(layer, "z")));
    }

    [Fact]
    public void A_position_that_follows_a_formula_or_the_music_is_not_dragged()
    {
        var layer = Add("ripples");
        Param("x").Kind = ParamKind.Formula;
        Param("x").Formula = "0.25 + 0.1 * t";
        Param("z").Kind = ParamKind.Music;
        var z = layer.Layer.Content.Params["z"];
        Assert.Equal(0.5f, _vm.Handles![0].Position.X); // where the formula puts it at the start: a quarter of the 2 m

        Drag(new Vector3(2, 2, 1));
        Assert.Equal("This position follows a formula or the music; change it in the parameters.", _vm.Status);
        Assert.Equal(new ExpressionParam("0.25 + 0.1 * t"), layer.Layer.Content.Params["x"]);
        Assert.Equal(z, layer.Layer.Content.Params["z"]);
        Assert.Equal(0.5f, Stored(layer, "y")); // what can be set is set
    }

    [Fact]
    public void Dragging_a_keyframed_position_sets_the_key_at_the_start()
    {
        var layer = Add("spherePulse");
        var x = Param("x");
        x.Kind = ParamKind.Keyframes; // a key at 0
        x.AddKeyCommand.Execute(null); // and one at 1 s
        Drag(new Vector3(2, 2, 0.5f));
        Assert.Equal([new Keyframe(0, 1f), new Keyframe(1, 0.5f)], ((KeyframeParam)layer.Layer.Content.Params["x"]).Keys);
    }

    [Fact]
    public void Every_ball_has_a_handle_in_its_color_and_moves_alone()
    {
        var layer = Add("balls");
        layer.AddBallCommand.Execute(null);
        Assert.Equal(["Ball 1", "Ball 2"], _vm.Handles!.Select(h => h.Label));
        Assert.Equal([Rgb.White, Red], _vm.Handles!.Select(h => h.Color));
        var first = _vm.Handles![0].Position;

        Drag(new Vector3(2, 4, 1), index: 1);
        Assert.Equal((1f, 1f, 1f), (Stored(layer, "2.x"), Stored(layer, "2.y"), Stored(layer, "2.z")));
        Assert.Equal([first, new Vector3(2, 4, 1)], _vm.Handles!.Select(h => h.Position));

        // Saved in meters, a ball is stored where it is dropped.
        layer.StoredUnit = CoordinateUnit.Meters;
        Drag(new Vector3(0.5f, 1f, 0.25f), index: 1);
        Assert.Equal((0.5f, 1f, 0.25f), (Stored(layer, "2.x"), Stored(layer, "2.y"), Stored(layer, "2.z")));
        Assert.Equal([first, new Vector3(0.5f, 1f, 0.25f)], _vm.Handles!.Select(h => h.Position));

        layer.Balls[1].Red = 0;
        layer.Balls[1].Blue = 1;
        Assert.Equal(Blue, _vm.Handles![1].Color);
        layer.RemoveBallCommand.Execute(null);
        Assert.Single(_vm.Handles!);
    }

    [Fact]
    public void A_wall_is_shown_flat_and_a_drag_on_it_leaves_z_alone()
    {
        var wall = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Curtain", Leds, ColorFormat.Rgb)]);
        (wall.Name, wall.Mode) = ("Wall", ScanMode.Wall2D);
        for (int i = 0; i < Leds; i++) wall.Leds[i].Position = new Vector3(i % 4, i / 4 * 2, 0); // 3 m wide, 2 m high
        _ws.SaveInstallation("wall", wall);
        _vm.Refresh();
        _vm.Selected = _vm.Installations.First(i => i.Id == "wall");
        Assert.True(_vm.IsFlat);

        var layer = Add("ripples");
        Assert.Equal(new Vector3(1.5f, 2, 0), _vm.Handles![0].Position);
        Drag(new Vector3(0.75f, 0.5f, 0));
        Assert.Equal((0.25f, 0.25f, 0.5f), (Stored(layer, "x"), Stored(layer, "y"), Stored(layer, "z")));
        Assert.Equal(new Vector3(0.75f, 0.5f, 0), _vm.Handles![0].Position);

        _vm.Selected = _vm.Installations.First(i => i.Id == "a");
        Assert.False(_vm.IsFlat);
    }

    [Fact]
    public void A_refused_drag_says_so_once_when_it_starts()
    {
        Add("ripples");
        Param("x").Kind = ParamKind.Formula;
        _vm.MoveHandleCommand.Execute(new HandleDrag(0, new Vector3(1, 1, 0.5f), true, false));
        Assert.StartsWith("This position follows a formula", _vm.Status);
        _vm.ShowName = "placed";
        _vm.SaveShowCommand.Execute(null); // says something else meanwhile
        string saved = _vm.Status;
        Assert.StartsWith("Saved", saved);
        _vm.MoveHandleCommand.Execute(new HandleDrag(0, new Vector3(1, 2, 0.5f), false, false));
        _vm.MoveHandleCommand.Execute(new HandleDrag(0, new Vector3(1, 2, 0.5f), false, true));
        Assert.Equal(0.5f, Stored(_vm.SelectedLayer!, "y"));
        Assert.Equal(saved, _vm.Status);
    }
    [Fact]
    public async Task An_effect_clicked_in_the_list_plays_until_the_list_loses_focus_then_what_played_before_comes_back()
    {
        var solid = _vm.Effects.First(e => e.TypeName == "solid");
        Add("solid", Blue);

        // Nothing playing: the click switches the output on, losing the focus switches the lights off.
        await _vm.PreviewEffect(solid);
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.Equal(1, (await Step()).R);
        Assert.True(Sent > 0);
        await _vm.PreviewEffect(null);
        Assert.False(_vm.IsPlaying);
        Assert.True(_device.IsOff);

        // A scene playing: it plays on afterwards.
        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());
        await _vm.PreviewEffect(solid);
        Assert.Equal(1, (await Step()).R);
        await _vm.PreviewEffect(null);
        Assert.True(_vm.IsPlaying);
        Assert.Equal(Blue, await Step());

        // Play ends it; the focus leaving later changes nothing.
        await _vm.PreviewEffect(solid);
        Assert.Equal(1, (await Step()).R);
        await _vm.PlayCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());
        await _vm.PreviewEffect(null);
        Assert.True(_vm.IsPlaying);
        Assert.Equal(Blue, await Step());

        // Stop while it previews: off for good.
        await _vm.PreviewEffect(solid);
        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
        await _vm.PreviewEffect(null);
        Assert.False(_vm.IsPlaying);

        // A looping layer preview comes back as well.
        await _vm.PreviewCommand.ExecuteAsync(null);
        Assert.Equal(Blue, await Step());
        await _vm.PreviewEffect(solid);
        Assert.Equal(1, (await Step()).R);
        await _vm.PreviewEffect(null);
        Assert.Equal(Blue, await Step());

        // Leaving the screen ends it.
        await _vm.PreviewEffect(solid);
        await _vm.LeaveAsync();
        Assert.False(_vm.IsPlaying);
        Assert.True(_device.IsOff);

        // No installation: a reason, no output.
        _vm.Selected = null;
        await _vm.PreviewEffect(solid);
        Assert.False(_vm.IsPlaying);
        Assert.Contains("installation", _vm.Status);
    }

    [Fact]
    public void The_list_previews_what_is_clicked_or_selected_while_it_has_focus_and_ends_that_when_the_focus_leaves()
    {
        var calls = new List<EffectInfo?>();
        var list = new EffectLibraryViewModel(_ => { }, _ => { }, preview: calls.Add);
        var (a, b) = (list.Items[1], list.Items[2]);

        list.Selected = a; // without focus, e.g. picked by the screen
        list.HasFocus = false;
        Assert.Empty(calls);

        list.HasFocus = true;
        list.Click(a); // an entry that was selected already
        Assert.Equal([a.Info], calls);
        list.Click(b); // a click selects
        list.Selected = b;
        Assert.Equal([a.Info, b.Info], calls);
        list.Selected = a; // arrow keys
        Assert.Equal([a.Info, b.Info, a.Info], calls);

        list.HasFocus = false;
        list.HasFocus = false;
        Assert.Equal([a.Info, b.Info, a.Info, null], calls);

        // A modifier is previewed on a simple effect below it.
        var modifier = EffectRegistry.All.First(i => i.Create() is Modifier);
        Assert.Equal(2, EffectDemoView.DemoScene(modifier).Layers.Count);
        Assert.Single(EffectDemoView.DemoScene(EffectRegistry.All.First(i => i.TypeName == "solid")).Layers);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void A_click_on_a_list_entry_previews_it_until_the_focus_goes_elsewhere()
    {
        var calls = new List<EffectInfo?>();
        var list = new EffectLibraryViewModel(_ => { }, _ => { }, preview: calls.Add);
        var view = new EffectLibraryView { DataContext = list };
        var other = new Avalonia.Controls.Button { Content = "Other" };
        var panel = new Avalonia.Controls.DockPanel();
        Avalonia.Controls.DockPanel.SetDock(other, Avalonia.Controls.Dock.Bottom);
        panel.Children.Add(other);
        panel.Children.Add(view);
        var window = new Avalonia.Controls.Window { Width = 400, Height = 600, Content = panel };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var row = window.GetVisualDescendants().OfType<Avalonia.Controls.ListBoxItem>().ElementAt(1);
        var at = row.TranslatePoint(new Avalonia.Point(100, 10), window)!.Value;
        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Assert.Equal([list.Items[1].Info], calls);
        window.MouseDown(at, Avalonia.Input.MouseButton.Left); // again: it starts over
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Assert.Equal([list.Items[1].Info, list.Items[1].Info], calls);

        other.Focus();
        Assert.Null(calls[^1]);
        Assert.Equal(3, calls.Count);

        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        Assert.Equal(4, calls.Count);
        window.Content = null; // the screen is left
        Assert.Null(calls[^1]);
    }
    /// <summary>Switching off does not return before <see cref="OffGate"/> completes.</summary>
    private sealed class SlowOff(VirtualDevice inner) : ILightDevice
    {
        public Task OffGate = Task.CompletedTask;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;
        public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => inner.SendFrameAsync(frame, ct);
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
        public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
        public async Task SetOffAsync(CancellationToken ct = default)
        {
            await OffGate;
            await inner.SetOffAsync(ct);
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task An_effect_clicked_while_the_lights_are_still_switching_off_plays_once_they_are_off()
    {
        var slow = new SlowOff(_device);
        var vm = new EffectTestViewModel(_ws, _settings, new OutputEngine(new DeviceSession((_, _) => slow, _time), _time, a => a()), _time, a => a(), new ShowDocument(_ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a())) { Fps = Fps };
        var solid = vm.Effects.First(e => e.TypeName == "solid");
        await vm.PreviewEffect(solid);
        Assert.True(vm.IsPlaying, vm.Status);

        var gate = new TaskCompletionSource();
        slow.OffGate = gate.Task;
        var ending = vm.PreviewEffect(null); // the focus left: the lights are going off
        var next = vm.PreviewEffect(solid);  // and the next entry is clicked at once
        Assert.False(ending.IsCompleted);
        Assert.False(next.IsCompleted);      // it waits for the stop
        gate.SetResult();
        await ending;
        await next;
        Assert.True(vm.IsPlaying, vm.Status);
        Assert.StartsWith("Playing", vm.Status);
        var before = vm.Colors;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !ReferenceEquals(vm.Colors, before), "the next frame");
        Assert.Equal(1, vm.Colors![0].R);

        await vm.PreviewEffect(null);
        Assert.False(vm.IsPlaying);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public void A_list_that_is_filtered_again_while_it_has_focus_starts_no_preview()
    {
        var calls = new List<EffectInfo?>();
        var list = new EffectLibraryViewModel(_ => { }, _ => { }, _ws.Presets, preview: calls.Add);
        var entry = list.Items.First(i => i.FamilyHeader == null); // not the first of its family
        list.Show(entry.Info);
        list.HasFocus = true;
        _ws.Presets.Save("mine", new Solid()); // the presets changed: the list is filled again
        list.Search = entry.Name;              // and again: the entry now leads its family, so it is selected anew
        Assert.NotNull(list.Selected);
        Assert.NotEqual(entry, list.Selected);
        Assert.Equal(entry.Info, list.Selected!.Info);
        Assert.Empty(calls);
    }

    // ----- property panel -----

    [Fact]
    public void The_key_strip_finds_the_key_under_the_pointer()
    {
        double[] times = [0, 1, 3];
        Assert.Equal(1, KeyStrip.KeyAt(times, span: 4, width: 400, x: 102));
        Assert.Equal(2, KeyStrip.KeyAt(times, 4, 400, 300));
        Assert.Equal(-1, KeyStrip.KeyAt(times, 4, 400, 200));
        Assert.Equal(0, KeyStrip.KeyAt(times, 0, 400, 3));   // span 0 → the last key or 1 s
    }

    [Fact]
    public void Every_effect_parameter_has_a_help_text()
    {
        foreach (var info in EffectRegistry.All)
            foreach (string key in info.Create().Params.Keys)
                Assert.False(string.IsNullOrWhiteSpace(ParamHelp.For(BallViewModel.ParamLabel(key))), $"{info.TypeName}: {key}");
        Assert.Null(ParamHelp.For("no such parameter"));
        Assert.Equal("How gradually the edge fades: 0 is a hard edge.", Add("sphere").Params.First(p => p.Name == "softness").Help);
    }

    [Fact]
    public void Position_parameters_are_listed_apart()
    {
        var sphere = Add("sphere");
        Assert.Equal(["X", "Y", "Z"], sphere.PositionParams.Select(p => p.Label));
        Assert.True(sphere.HasPosition);
        Assert.DoesNotContain(sphere.ShapeParams, p => p.Label is "X" or "Y" or "Z");
        Assert.Equal(sphere.Params.Count, sphere.ShapeParams.Count + 3);
        Assert.Contains(sphere.ShapeParams, p => p.Label == "Radius");

        var solid = Add("solid");
        Assert.False(solid.HasPosition);
        Assert.Empty(solid.PositionParams);

        var balls = Add("balls"); // a ball's position stays with the ball
        Assert.False(balls.HasPosition);
        Assert.Contains(balls.Balls[0].Params, p => p.Label == "X");
    }

    /// <summary>The visible sections of a layer editor by their header text.</summary>
    private static Dictionary<string, Avalonia.Controls.Expander> Sections(Avalonia.Controls.Window window) =>
        window.GetVisualDescendants().OfType<Avalonia.Controls.Expander>().Where(e => e.IsEffectivelyVisible)
            .ToDictionary(e => ((Visual)e.Header!).GetSelfAndVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First().Text!);

    private static Avalonia.Controls.Window Shown(Avalonia.Controls.Control content, double width = 360, double height = 2000)
    {
        var window = new Avalonia.Controls.Window { Width = width, Height = height, Content = content };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        return window;
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_layer_editor_shows_its_fields_in_sections()
    {
        var balls = Add("balls");
        balls.AddBallCommand.Execute(null);
        var window = Shown(new LayerEditorView { DataContext = balls });
        var sections = Sections(window);
        Assert.Equal(["Layer", "Effect", "Ball 1", "Ball 2", "Masks"], sections.Keys);
        Assert.All(sections.Values, e => Assert.True(e.IsExpanded));

        // The "?" in a heading opens its help; the section stays open. A click on the heading beside it folds it.
        var masks = sections["Masks"];
        var help = ((Visual)masks.Header!).GetVisualDescendants().OfType<Help>().Single();
        Click(help, help.Bounds.Width / 2);
        Assert.True(masks.IsExpanded);
        var heading = ((Visual)masks.Header!).GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First();
        Click(heading, 2);
        Assert.False(masks.IsExpanded);
        SectionMemory.Forget();
        window.Close();

        void Click(Visual on, double x)
        {
            var at = on.TranslatePoint(new Point(x, on.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, Avalonia.Input.MouseButton.Left);
            window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }

        window = Shown(new LayerEditorView { DataContext = Add("sphere") });
        Assert.Equal(["Layer", "Color", "Effect", "Position", "Masks"], Sections(window).Keys);
        // x, y and z are in Position, the others in Effect
        var inPosition = Sections(window)["Position"].GetVisualDescendants().OfType<ParamEditorView>().Select(v => ((ParamViewModel)v.DataContext!).Label);
        Assert.Equal(["X", "Y", "Z"], inPosition);
        window.Close();

        window = Shown(new LayerEditorView { DataContext = Add("expression") });
        Assert.Contains("Expression", Sections(window).Keys);
        window.Close();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_priority_box_takes_what_was_typed_when_it_is_committed_and_shows_what_it_took()
    {
        var layer = Add("solid");
        var window = Shown(new LayerEditorView { DataContext = layer });
        var box = window.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().Single(b => b.Name == "PriorityBox");
        box.Focus();
        box.Text = "-"; // on the way to -2: no error, nothing taken yet
        box.Text = "-2.4";
        Assert.Equal(0, layer.Priority);
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(-2, layer.Priority);
        Assert.Equal("-2", box.Text);
        window.Close();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void A_closed_section_stays_closed_for_the_session()
    {
        try
        {
            var window = Shown(new LayerEditorView { DataContext = Add("sphere") });
            Sections(window)["Masks"].IsExpanded = false;
            window.Close();

            window = Shown(new LayerEditorView { DataContext = Add("solid") });
            var sections = Sections(window);
            Assert.False(sections["Masks"].IsExpanded);
            Assert.True(sections["Layer"].IsExpanded);
            window.Close();
        }
        finally { SectionMemory.Forget(); }
        var again = Shown(new LayerEditorView { DataContext = Add("solid") });
        Assert.True(Sections(again)["Masks"].IsExpanded);
        again.Close();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void A_parameter_row_has_the_mode_beside_the_value_and_the_unit_beside_it()
    {
        Add("sphere");
        var x = Param("x");
        var view = new ParamEditorView { DataContext = x };
        var window = Shown(view, 360, 300);
        T[] All<T>() where T : Avalonia.Controls.Control => [.. window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible)];
        double Left(Visual v) => v.TranslatePoint(default, view)!.Value.X;

        var mode = Assert.Single(All<Avalonia.Controls.ListBox>(), l => l.Name == "Mode");
        Assert.Equal(4, mode.ItemCount);
        Assert.Equal(0, mode.SelectedIndex);
        Assert.False(mode.AutoScrollToSelectedItem); // showing the mode must not scroll the panel to it
        var box = Assert.Single(All<Avalonia.Controls.TextBox>());
        var unit = Assert.Single(All<Avalonia.Controls.TextBlock>(), t => t.Classes.Contains("unit"));
        Assert.Equal("m", unit.Text);
        Assert.True(Left(unit) > Left(box), "the unit is right of the value");
        Assert.True(Left(mode) > Left(unit), "the mode is right of the unit");
        Assert.True(box.Bounds.Height < 40, $"the value box is one line high, not {box.Bounds.Height}");
        Assert.Equal(Math.Round(box.Bounds.Y + box.Bounds.Height / 2), Math.Round(mode.Bounds.Y + mode.Bounds.Height / 2)); // on one line
        Assert.Contains(All<Help>(), h => h.Text == x.Help);
        Assert.Equal(("=", "◆", "♫", "f(x)"), (Glyph(ParamKind.Constant), Glyph(ParamKind.Keyframes), Glyph(ParamKind.Music), Glyph(ParamKind.Formula)));
        Assert.Equal("Keys", ParamViewModel.KindName.Convert(ParamKind.Keyframes, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

        mode.SelectedIndex = 1;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(ParamKind.Keyframes, x.Kind);
        Assert.Single(All<KeyStrip>());
        // The whole choice says what it is, not only its glyph.
        Assert.Equal(["Fixed", "Keys", "Music", "Formula"], All<Avalonia.Controls.ListBoxItem>().Where(i => i.DataContext is ParamKind).Select(Avalonia.Controls.ToolTip.GetTip));
        x.Kind = ParamKind.Formula; // and the switch follows the parameter
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, mode.SelectedIndex);
        // A formula gives the value as it is saved: here 0 to 1, whatever unit the numbers are shown in.
        var formula = Assert.Single(All<Avalonia.Controls.TextBox>());
        var saved = Assert.Single(All<Avalonia.Controls.TextBlock>(), t => t.Classes.Contains("unit"));
        Assert.Equal(("0–1", "0–1"), (saved.Text, x.FormulaUnit));
        Assert.True(Left(saved) > Left(formula));
        Assert.Equal("", Param("softness").FormulaUnit);
        Assert.Contains(All<Help>(), h => h.Text == x.FormulaHint);
        window.Close();

        static object? Glyph(ParamKind kind) => ParamViewModel.KindGlyph.Convert(kind, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Keys_are_added_and_moved_with_the_mouse()
    {
        _vm.PreviewSeconds = 4;
        Add("solid");
        var x = Param("brightness");
        Assert.Equal((0, 1), (x.Min, x.Max)); // 1 is full
        x.Kind = ParamKind.Keyframes;
        x.AddKeyCommand.Execute(null);
        (x.Keys[1].Time, x.Keys[1].Value) = (4, 0);
        var view = new ParamEditorView { DataContext = x };
        var window = Shown(view, 330, 400);
        var strip = Assert.Single(view.GetVisualDescendants().OfType<KeyStrip>());

        Press(1);
        Assert.Equal([0.0, 1, 4], x.Keys.Select(k => k.Time));
        Assert.Equal(0.75, x.Keys[1].Value, 3); // on the way from 1 to 0: nothing jumps
        Assert.Same(x.Keys[1], x.SelectedKey);

        var added = x.Keys[1];
        Move(3); // the same press goes on as a drag
        Assert.Equal(3, added.Time);
        Release(3);

        // The curve: high at the start, low at the end, and flat before a hard cut.
        var curve = strip.Curve(4);
        Assert.Equal((6, strip.Bounds.Height - 6), (curve[0].Y, curve[^1].Y));
        Assert.True(curve[curve.Count / 4].Y > curve[0].Y);
        x.Keys[0].Easing = Easing.Hold;
        Assert.Equal(6, strip.Curve(4)[curve.Count / 2].Y);
        x.Keys[0].Easing = Easing.Linear;

        // Past the last key and off the end: it stops at the end, the strip keeps its scale, and the list is in time order again.
        var first = x.Keys[0];
        Press(0);
        Move(2);
        Assert.Equal(2, first.Time);
        Move(3.5);
        Assert.Equal(3.5, first.Time);
        Release(3.5);
        Assert.Equal([3.0, 3.5, 4], x.Keys.Select(k => k.Time));
        Assert.Same(first, x.SelectedKey);
        Press(3.5);
        Move(9);
        Release(9);
        Assert.Equal(4, first.Time);
        Assert.Equal([3.0, 4, 4], ((KeyframeParam)_vm.SelectedLayer!.Layer.Content.Params["brightness"]).Keys.Select(k => k.Time));

        // A click alone moves nothing.
        added.Time = 1.23456;
        Press(1.24);
        Release(1.24);
        Assert.Equal(1.23456, added.Time);
        window.Close();

        Point Pixel(double seconds) => strip.TranslatePoint(new Point(6 + seconds / 4 * (strip.Bounds.Width - 12), strip.Bounds.Height / 2), window)!.Value;
        void Press(double seconds) => window.MouseDown(Pixel(seconds), Avalonia.Input.MouseButton.Left);
        void Move(double seconds) => window.MouseMove(Pixel(seconds));
        void Release(double seconds)
        {
            window.MouseUp(Pixel(seconds), Avalonia.Input.MouseButton.Left);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Tooltips_stand_above_the_control_where_the_pointer_does_not_cover_them() =>
        Assert.All((Avalonia.Controls.Control[])[new Avalonia.Controls.Button { [Avalonia.Controls.ToolTip.TipProperty] = "tip" }, new Help { Text = "help" }], c =>
            Assert.Equal((Avalonia.Controls.PlacementMode.Top, -4.0), (Avalonia.Controls.ToolTip.GetPlacement(c), Avalonia.Controls.ToolTip.GetVerticalOffset(c))));

    [Fact]
    public void Masks_are_drawn_as_their_shape()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("d", "virtual", "d", "D", 8, ColorFormat.Rgb)]);
        for (int i = 0; i < 8; i++) inst.Leds[i].Position = new Vector3(i % 2 * 2, i / 2 % 2, i / 4);
        var room = LedGeometry.From(inst); // 2 x 1 x 1 m
        foreach (var led in inst.Leds) led.Position = led.Position with { Z = 0.5f };
        var wall = LedGeometry.From(inst);

        // A height band goes around the whole room; on a wall it is a rectangle.
        var (low, high) = Bounds(new HeightBandMask(0.25f, 0.75f), room, false);
        Assert.True(low.X < 0 && low.Z < 0 && high.X > 2 && high.Z > 1);
        Assert.Equal((0.25f, 0.75f), (low.Y, high.Y));
        Assert.Equal(4, Lines(new HeightBandMask(0.25f, 0.75f), wall, true)!.Count);

        (low, high) = Bounds(new SliceMask(Axis.X, 1f, 0.5f, CoordinateUnit.Meters), room, false);
        Assert.Equal((0.75f, 1.25f), (low.X, high.X));
        Assert.Null(Lines(new SliceMask(Axis.Z, 0.5f, 0.5f), wall, true)); // cuts the depth: nothing to see from the front

        (low, high) = Bounds(new BoxMask(new Vector3(0.5f, 0, 0), new Vector3(1, 0.5f, 9)), room, false);
        Assert.Equal((new Vector3(1, 0, 0), new Vector3(2, 0.5f, 1.06f)), (low, high)); // no farther out than the room

        // In percent a sphere is as wide as the room is; on a wall it is what it cuts out of it.
        (low, high) = Bounds(new SphereMask(new Vector3(0.5f), 0.5f), room, false);
        Near(new Vector3(0, 0, 0), low);
        Near(new Vector3(2, 1, 1), high);
        (low, high) = Bounds(new SphereMask(new Vector3(1, 0.5f, 0.1f), 0.5f, CoordinateUnit.Meters), wall, true);
        Near(new Vector3(0.7f, 0.2f, 0.5f), low);
        Near(new Vector3(1.3f, 0.8f, 0.5f), high);
        Assert.Null(Lines(new SphereMask(new Vector3(1, 0.5f, -1f), 0.5f, CoordinateUnit.Meters), wall, true)); // it does not reach the wall

        (low, _) = Bounds(new AngleSectorMask(-1, 1), room, false);
        Assert.Equal(1, low.X, 4); // a wedge from the middle to +X
        Assert.Null(Lines(new AngleSectorMask(-1, 1), wall, true));

        // Every one of several masks; none for a mask that is no shape, or numbers that are none.
        Assert.Equal(16, Lines(new AllMask([new HeightBandMask(0, 1), new AllMask([new HeightBandMask(0, 1), new ChainRangeMask("d", 0, 1), new HeightBandMask(0, 1)]), new HeightBandMask(0, 1)]), wall, true)!.Count);
        Assert.Null(Lines(new ChainRangeMask("d", 0, 1), room, false));
        Assert.Null(Lines(new SphereMask(new Vector3(float.NaN), float.NaN), room, false));
        Assert.Null(Lines(null, room, false));

        IReadOnlyList<ViewLine>? Lines(Mask? mask, LedGeometry geometry, bool flat) => PositionHandles.MaskLines(
            new LayerViewModel(new Layer { Content = new Solid(), Mask = mask }, new EditorContext(new AppSettings(), change => change()) { Geometry = geometry }), geometry, flat);
        (Vector3, Vector3) Bounds(Mask mask, LedGeometry geometry, bool flat)
        {
            var ends = Lines(mask, geometry, flat)!.SelectMany(l => new[] { l.A, l.B }).ToList();
            return (ends.Aggregate(Vector3.Min), ends.Aggregate(Vector3.Max));
        }
        static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < 0.01f, $"{expected} {actual}");
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Key_rows_fit_a_360_pixel_panel()
    {
        _vm.PreviewSeconds = 4;
        Add("sphere");
        var x = Param("radius");
        Assert.Equal(4, x.Span);
        x.Kind = ParamKind.Keyframes;
        x.AddKeyCommand.Execute(null);
        x.Keys[1].Time = 3;
        x.KeysOpen = true;
        var view = new ParamEditorView { DataContext = x };
        var window = Shown(view, 330, 400);

        foreach (var visual in view.GetVisualDescendants().Where(v => v.IsEffectivelyVisible))
        {
            double right = visual.TranslatePoint(new Point(visual.Bounds.Width, 0), view)!.Value.X;
            Assert.True(right <= 330.5, $"{visual} ends at {right}");
        }
        // Each key: time, value and remove on one line, the easing on the next.
        var rows = view.GetVisualDescendants().OfType<Avalonia.Controls.ListBoxItem>().Where(i => i.DataContext is KeyframeViewModel).ToList();
        Assert.Equal(2, rows.Count);
        var boxes = rows[0].GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().Where(b => b.Classes.Contains("num")).ToList();
        var easing = Assert.Single(rows[0].GetVisualDescendants().OfType<Avalonia.Controls.ComboBox>());
        Assert.DoesNotContain(rows[1].GetVisualDescendants().OfType<Avalonia.Controls.ComboBox>(), c => c.IsEffectivelyVisible); // nothing after the last
        Assert.Equal(2, boxes.Count);
        Assert.True(easing.TranslatePoint(default, view)!.Value.Y >= boxes[0].TranslatePoint(new Point(0, boxes[0].Bounds.Height), view)!.Value.Y);

        var strip = Assert.Single(view.GetVisualDescendants().OfType<KeyStrip>());
        Assert.Null(x.SelectedKey);
        var second = strip.TranslatePoint(new Point(3.0 / 4 * strip.Bounds.Width, strip.Bounds.Height / 2), window)!.Value;
        window.MouseDown(second, Avalonia.Input.MouseButton.Left);
        window.MouseUp(second, Avalonia.Input.MouseButton.Left);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Same(x.Keys[1], x.SelectedKey);
        Assert.True(rows[1].IsSelected);

        // The first and the last diamond are whole inside the strip: a press at either end finds them.
        x.Keys[1].Time = 4;
        Press(1);
        Assert.Same(x.Keys[0], x.SelectedKey);
        Press(strip.Bounds.Width - 1);
        Assert.Same(x.Keys[1], x.SelectedKey);
        Press(strip.Bounds.Width / 2);
        Assert.Equal([0.0, 2, 4], x.Keys.Select(k => k.Time)); // nothing there: a new key
        Assert.Same(x.Keys[1], x.SelectedKey);

        // Up and Down in a number box belong to the box: the other key is not picked and the box keeps the focus.
        boxes[0].Focus();
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.ArrowUp, Avalonia.Input.RawInputModifiers.None);
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.ArrowDown, Avalonia.Input.RawInputModifiers.None);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Same(x.Keys[1], x.SelectedKey);
        Assert.True(boxes[0].IsFocused);

        // The arrow puts the rows away; the strip stays, and the parameter remembers.
        x.ToggleKeysCommand.Execute(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(rows[0].IsEffectivelyVisible);
        Assert.True(strip.IsEffectivelyVisible);
        Assert.False(new ParamViewModel("radius", null, _ => { }).KeysOpen);
        x.KeysOpen = true;
        Assert.True(new ParamViewModel("radius", null, _ => { }).KeysOpen);
        SectionMemory.Forget();

        // The strip follows the length of what plays.
        _vm.PreviewSeconds = 8;
        Assert.Equal((8, 8), (x.Span, strip.Span));
        window.Close();

        void Press(double at)
        {
            var point = strip.TranslatePoint(new Point(at, strip.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, Avalonia.Input.MouseButton.Left);
            window.MouseUp(point, Avalonia.Input.MouseButton.Left);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
    }
}
