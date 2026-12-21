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
        _vm = new EffectTestViewModel(_ws, _settings, new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a()), _time, a => a()) { Fps = Fps };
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
        Assert.Null(sweep.CenterFields);
        sweep.Axis = Axis.X;
        Assert.Equal(Axis.X, ((PlaneSweep)sweep.Layer.Content).Axis);

        foreach (string effect in new[] { "spherePulse", "ripples", "beatBurst" })
        {
            var layer = Add(effect);
            Assert.False(layer.HasAxis);
            var fields = layer.CenterFields!;
            Assert.Equal((1.0, "m", "Center X"), (fields[0].Value, fields[0].Unit, fields[0].Label)); // 50 % of 2 m
            fields[0].Value = 0.5;
            fields[2].Value = 1;
            var p = layer.Layer.Content.Params;
            var center = new Vector3(((ConstantParam)p["x"]).Value, ((ConstantParam)p["y"]).Value, ((ConstantParam)p["z"]).Value);
            Assert.Equal((0.25f, 1f), (center.X, center.Z));
            Assert.Equal(effect == "ripples" ? 1f : 0.5f, center.Y); // untouched
        }

        _settings.DisplayUnit = CoordinateUnit.Percent;
        Assert.Equal((25.0, "%"), (_vm.SelectedLayer!.CenterFields![0].Value, _vm.SelectedLayer.CenterFields[0].Unit));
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
        var vm = new EffectTestViewModel(_ws, new AppSettings { LastInstallationId = "hw" }, engine, post: a => a());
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
        var shell = App.CreateShell(_ws, _settings);
        var vm = shell.Pages.OfType<EffectTestViewModel>().Single();
        vm.SelectedEffect = vm.Effects.First(e => e.TypeName == "sphere");
        vm.AddLayerCommand.Execute(null);
        vm.SelectedLayer!.NewMaskKind = MaskKind.Box;
        vm.SelectedLayer.AddMaskCommand.Execute(null);
        string before = System.Text.Json.JsonSerializer.Serialize(vm.SelectedLayer.Layer.Content.Params);
        var window = new Avalonia.Controls.Window { Width = 1300, Height = 800, Content = new Views.MainView { DataContext = shell } };
        window.Show();

        shell.NavigateCommand.Execute("Effects");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        _settings.DisplayUnit = CoordinateUnit.Meters;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<EffectTestView>());
        Assert.True(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<Avalonia.Controls.Slider>().Count() >= 9);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(vm.SelectedLayer!.Layer.Content.Params));
        Assert.Equal(new BoxMask(Vector3.Zero, Vector3.One), vm.SelectedLayer.Layer.Mask);
        Assert.Equal(CoordinateUnit.Percent, ((SphereEffect)vm.SelectedLayer.Layer.Content).Unit);
    }
}
