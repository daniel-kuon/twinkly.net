using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>Palette and color swatches, the number beside a slider and the wheel on it, and undo in the scene editor.</summary>
public sealed class UndoAndPreviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-undo-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly AppSettings _settings = new();
    private readonly ShowDocument _doc;
    private readonly EffectTestViewModel _vm;

    public UndoAndPreviewTests()
    {
        var ws = Workspace.Open(_root);
        _doc = new ShowDocument(ws, _time, a => a());
        _vm = new EffectTestViewModel(ws, _settings, new OutputEngine(new DeviceSession((_, _) => new VirtualDevice("dev", 8), _time), _time, a => a()),
            _time, a => a(), _doc);
    }

    public void Dispose()
    {
        _doc.Writing.Wait(TimeSpan.FromSeconds(10)); // an autosave on its way holds a file in the folder
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private LayerViewModel Add(string effect)
    {
        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == effect);
        _vm.AddLayerCommand.Execute(null);
        return _vm.SelectedLayer!;
    }

    private ParamViewModel Brightness => _vm.Params.First(p => p.Name == "brightness");
    private float Stored => ((ConstantParam)_vm.SelectedLayer!.Layer.Content.Params["brightness"]).Value;

    // ----- swatches -----

    [Fact]
    public void A_palette_is_offered_with_a_swatch_of_its_stops()
    {
        Rgb[] stops = [new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)];
        var gradient = Assert.IsAssignableFrom<ILinearGradientBrush>(new PaletteChoice("Mine", stops).Swatch);
        Assert.Equal([(0.0, Colors.Red), (0.5, Colors.Lime), (1.0, Colors.Blue)], gradient.GradientStops.Select(s => (s.Offset, s.Color)));
        Assert.Equal(Colors.Lime, Assert.IsAssignableFrom<ISolidColorBrush>(new PaletteChoice("One", [stops[1]]).Swatch).Color);
        Assert.Null(new PaletteChoice("Gone", []).Swatch);

        // The show's palettes come first, then the built-in ones; picking one stores its name.
        _doc.Show.Palettes.Add(new Palette("Mine", stops));
        var layer = Add("chase");
        Assert.Equal("Mine", layer.Palettes![0].Name);
        Assert.Equal(stops, layer.Palettes[0].Stops);
        Assert.Contains(layer.Palettes, p => p.Name == "Fire" && p.Stops.Count == Palette.BuiltIn.First(b => b.Name == "Fire").Stops.Length);
        Assert.Equal(layer.PaletteName, layer.SelectedPalette!.Name);
        layer.SelectedPalette = layer.Palettes[0];
        Assert.Equal("Mine", ((PaletteEffect)layer.Layer.Content).PaletteName);
        layer.SelectedPalette = null; // the list is being rebuilt
        Assert.Equal("Mine", layer.PaletteName);
    }

    [Fact]
    public void A_color_has_a_swatch()
    {
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(ColorText.ToBrush.Convert("#FF8000", typeof(IBrush), null, CultureInfo.InvariantCulture));
        Assert.Equal(Color.FromRgb(255, 128, 0), brush.Color);
        var layer = Add("solid");
        var seen = new List<string?>();
        layer.PropertyChanged += (_, e) => seen.Add(e.PropertyName);
        layer.Green = 0.25;
        Assert.Contains(nameof(LayerViewModel.ColorHex), seen); // what the swatch is bound to
    }

    // ----- sliders -----

    [AvaloniaFact]
    public void The_wheel_on_a_slider_changes_its_value_by_a_step_and_stays_in_range()
    {
        var slider = new Slider { Minimum = 0, Maximum = 1, Value = 0.5 };
        Assert.True(SliderWheel.Turn(slider, new Vector(0, 1)));  // up: a hundredth of the range
        Assert.Equal(0.51, slider.Value);
        Assert.True(SliderWheel.Turn(slider, new Vector(-1, 0))); // tilted right: up as well
        Assert.Equal(0.52, slider.Value);
        SliderWheel.Turn(slider, new Vector(0, -2));
        Assert.Equal(0.5, slider.Value);
        SliderWheel.Turn(slider, new Vector(0, 80));
        Assert.Equal(1, slider.Value);
        Assert.False(SliderWheel.Turn(slider, new Vector(0, 1))); // at its end: nothing changes, the page may scroll
        SliderWheel.Turn(slider, new Vector(0, -200));
        Assert.Equal(0, slider.Value);
        Assert.False(SliderWheel.Turn(slider, new Vector(0, -1)));
        Assert.False(SliderWheel.Turn(slider, default));

        var fps = new Slider { Minimum = 1, Maximum = 60, SmallChange = 5, Value = 10 };
        SliderWheel.Turn(fps, new Vector(0, 1)); // its own step
        Assert.Equal(15, fps.Value);

        var exposure = new Slider { Minimum = -11, Maximum = -2, TickFrequency = 1, IsSnapToTickEnabled = true, Value = -8 };
        SliderWheel.Turn(exposure, new Vector(0, 1)); // a slider that snaps moves a whole tick
        Assert.Equal(-7, exposure.Value);
    }

    [AvaloniaFact]
    public void The_wheel_over_a_slider_does_not_scroll_the_page()
    {
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, Width = 200, Margin = new Thickness(0, 300, 0, 0) };
        var panel = new StackPanel { Height = 2000 };
        panel.Children.Add(slider);
        var scroll = new ScrollViewer { Content = panel };
        var window = new Window { Width = 400, Height = 600, Content = scroll };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        SliderWheel.Register(); // again: still one step a notch
        var at = slider.TranslatePoint(new Point(100, slider.Bounds.Height / 2), window)!.Value;
        window.MouseWheel(at, new Vector(0, -1));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(49, slider.Value);
        Assert.Equal(0, scroll.Offset.Y);

        slider.Value = 0; // at its end the wheel is the page's again
        window.MouseWheel(at, new Vector(0, -1));
        Dispatcher.UIThread.RunJobs();
        Assert.True(scroll.Offset.Y > 0);
        scroll.Offset = default;
        Dispatcher.UIThread.RunJobs();
        slider.Value = 49;

        window.MouseWheel(new Point(300, 100), new Vector(0, -1)); // beside it: the page scrolls
        Dispatcher.UIThread.RunJobs();
        Assert.True(scroll.Offset.Y > 0);
        Assert.Equal(49, slider.Value);
        window.Close();
    }

    [Fact]
    public void The_number_beside_a_slider_is_rounded_and_takes_what_is_typed()
    {
        var de = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal("0.123", NumberText.Three.Convert(0.12349, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("0.12346", NumberText.Five.Convert(0.123456, typeof(string), null, CultureInfo.InvariantCulture)); // an effect parameter
        Assert.Equal(0.5, NumberText.Five.ConvertBack("0.5", typeof(double), null, de)); // not 5
        Assert.Equal((0.05, 1.0, 0.0), (NumberText.Clamp(0, 0.05, 1), NumberText.Clamp(7, 0, 1), NumberText.Clamp(double.NaN, 0, 1)));
        Assert.Equal("0,5", NumberText.Three.Convert(0.5, typeof(string), null, de));
        Assert.Equal("7", NumberText.Whole.Convert(7.4, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal(0.25, NumberText.Three.ConvertBack("0.25", typeof(double), null, CultureInfo.InvariantCulture));
        Assert.Equal(0.25, NumberText.Three.ConvertBack("0,25", typeof(double), null, de));
        Assert.Equal(0.25, NumberText.Three.ConvertBack("0.25", typeof(double), null, de)); // a point is a decimal point everywhere
        Assert.Equal(12, NumberText.Whole.ConvertBack("12.4", typeof(int), null, CultureInfo.InvariantCulture));
        Assert.IsType<BindingNotification>(NumberText.Three.ConvertBack("abc", typeof(double), null, CultureInfo.InvariantCulture));
    }

    [AvaloniaFact]
    public void The_layer_editor_shows_swatches_and_numbers_and_takes_the_wheel_as_one_undo_step()
    {
        var solid = Add("solid");
        var view = new LayerEditorView { DataContext = solid };
        var window = new Window { Width = 400, Height = 900, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        T[] All<T>() where T : Control => [.. Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<T>().Where(c => c.IsEffectivelyVisible)];

        // Opacity: the number beside the slider is the value, typed or turned.
        var opacity = All<Slider>()[0];
        var box = (TextBox)((DockPanel)opacity.Parent!).Children.First(c => c is TextBox);
        Assert.Equal("1", box.Text);
        box.Focus();
        box.Text = "7";
        Assert.Equal(1f, solid.Layer.Opacity); // not while typing
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
        Assert.Equal((1f, "1"), (solid.Layer.Opacity, box.Text)); // kept in the slider's range
        box.Text = 0.25.ToString(CultureInfo.CurrentCulture);
        opacity.Focus(); // leaving the box takes the number too
        Assert.Equal(0.25f, solid.Layer.Opacity);
        Assert.Equal(0.25, opacity.Value);
        solid.Red = 3;
        Assert.Equal((1.0, 1f), (solid.Red, ((ColorEffect)solid.Layer.Content).Color.R));
        _time.Advance(TimeSpan.FromSeconds(1));
        int steps = Steps();
        var at = opacity.TranslatePoint(new Point(opacity.Bounds.Width / 2, opacity.Bounds.Height / 2), window)!.Value;
        for (int i = 0; i < 5; i++) window.MouseWheel(at, new Vector(0, 1));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0.3f, solid.Layer.Opacity);
        Assert.Equal(0.3.ToString(CultureInfo.CurrentCulture), box.Text);
        Assert.Equal(steps + 1, Steps()); // one turn of the wheel

        // The color swatch follows the sliders.
        var swatch = All<Border>().First(b => b.Background is ISolidColorBrush && b.Width == 28);
        solid.ColorHex = "#00FF00";
        Assert.Equal(Colors.Lime, ((ISolidColorBrush)swatch.Background!).Color);

        // A palette is picked by its entry; the closed box shows the entry's swatch too.
        var chase = Add("chase");
        view.DataContext = chase;
        Dispatcher.UIThread.RunJobs();
        var combo = All<ComboBox>().First(c => c.SelectedItem is PaletteChoice);
        Assert.Equal(chase.PaletteName, ((PaletteChoice)combo.SelectedItem!).Name);
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(combo).OfType<Border>(), b => b.Background is IGradientBrush);
        combo.SelectedItem = chase.Palettes!.First(p => p.Name == "Ice");
        Assert.Equal("Ice", ((PaletteEffect)chase.Layer.Content).PaletteName);
        window.Close();

        int Steps()
        {
            int n = 0;
            for (; _doc.Undo(a => a()); n++) { }
            for (int i = 0; i < n; i++) _doc.Redo(a => a());
            return n;
        }
    }

    // ----- undo -----

    [Fact]
    public void Undo_and_redo_take_back_a_parameter_and_a_layer_on_the_Effects_screen()
    {
        Assert.False(_vm.CanUndo);
        int before = _vm.Layers.Count;
        Add("solid");
        Brightness.Value = 0.5;
        Assert.True(_vm.CanUndo);
        Assert.False(_vm.CanRedo);

        _vm.UndoCommand.Execute(null); // the parameter
        Assert.Equal(1f, Stored);
        Assert.Equal(1, Brightness.Value);
        Assert.Equal(before + 1, _vm.Layers.Count);
        Assert.Same(_doc.Show.Scenes[0].Layers[^1], _vm.SelectedLayer!.Layer); // the editor shows what came back
        _vm.UndoCommand.Execute(null); // the layer
        Assert.Equal(before, _vm.Layers.Count);
        Assert.Equal(before, _doc.Show.Scenes[0].Layers.Count);
        Assert.False(_vm.CanUndo);
        _vm.UndoCommand.Execute(null); // nothing left: nothing happens
        Assert.Equal(before, _vm.Layers.Count);

        _vm.RedoCommand.Execute(null);
        _vm.RedoCommand.Execute(null);
        _vm.SelectedLayer = _vm.Layers[^1];
        Assert.Equal(0.5f, Stored);
        Assert.False(_vm.CanRedo);
        Assert.True(_doc.IsDirty);
    }

    [Fact]
    public void A_slider_drag_is_one_undo_step()
    {
        Add("solid");
        Brightness.Value = 0.9; // a drag, or a turn of the wheel
        Brightness.Value = 0.8;
        _time.Advance(TimeSpan.FromSeconds(0.4));
        Brightness.Value = 0.7;
        _time.Advance(TimeSpan.FromSeconds(0.6)); // let go: the next one is a new step
        Brightness.Value = 0.6;
        _vm.SelectedLayer!.Opacity = 0.5; // another value, at once: a step of its own
        _vm.SelectedLayer.Opacity = 0.4;

        _vm.UndoCommand.Execute(null);
        Assert.Equal((1f, 0.6f), (_vm.SelectedLayer!.Layer.Opacity, Stored));
        _vm.UndoCommand.Execute(null);
        Assert.Equal(0.7f, Stored);
        _vm.UndoCommand.Execute(null);
        Assert.Equal(1f, Stored);
        _vm.UndoCommand.Execute(null); // the layer
        Assert.False(_vm.CanUndo);
    }

    [Fact]
    public void Scenes_layer_order_masks_and_balls_are_undo_steps()
    {
        var first = Add("solid");
        var second = Add("balls");
        int steps = 2;

        _vm.MoveLayerCommand.Execute("-1"); // one step, though both layers change priority too
        steps++;
        Assert.Same(second.Layer, _vm.SelectedScene!.Scene.Layers[^2]);
        _vm.UndoCommand.Execute(null);
        Assert.IsType<Balls>(_vm.SelectedScene!.Scene.Layers[^1].Content);
        Assert.Equal(_vm.Layers.Count - 2, _vm.Layers.IndexOf(_vm.SelectedLayer!)); // the selection stays where it was
        _vm.RedoCommand.Execute(null);
        Assert.IsType<Solid>(_vm.SelectedScene!.Scene.Layers[^1].Content);

        _vm.SelectedLayer = _vm.Layers.First(l => l.IsBalls);
        _vm.SelectedLayer.AddBallCommand.Execute(null);
        _vm.SelectedLayer.Balls[1].ColorHex = "#00FF00"; // three channels, one step
        _vm.SelectedLayer.AddMaskCommand.Execute(null);
        _vm.SelectedLayer.Enabled = false;
        steps += 4;
        _vm.AddSceneCommand.Execute(null);
        _vm.SelectedScene!.Name = "Glow";
        _vm.RemoveSceneCommand.Execute(null);
        steps += 3;

        _vm.UndoCommand.Execute(null);
        Assert.Equal("Glow", _vm.Scenes[^1].Name);
        _vm.UndoCommand.Execute(null);
        Assert.Equal("Scene 2", _vm.Scenes[^1].Name);
        _vm.UndoCommand.Execute(null);
        Assert.Single(_vm.Scenes);
        var balls = _vm.Layers.First(l => l.IsBalls);
        Assert.False(balls.Enabled);
        _vm.UndoCommand.Execute(null);
        Assert.True(_vm.Layers.First(l => l.IsBalls).Layer.Enabled);
        _vm.UndoCommand.Execute(null);
        Assert.Null(_vm.Layers.First(l => l.IsBalls).Layer.Mask);
        _vm.UndoCommand.Execute(null);
        Assert.NotEqual(new Rgb(0, 1, 0), ((Balls)_vm.Layers.First(l => l.IsBalls).Layer.Content).Colors[1]);
        _vm.UndoCommand.Execute(null);
        Assert.Single(_vm.Layers.First(l => l.IsBalls).Balls);

        int undone = 7;
        for (; _vm.CanUndo; undone++) _vm.UndoCommand.Execute(null);
        Assert.Equal(steps, undone);
    }

    [Fact]
    public void Undo_and_coming_back_from_the_Timeline_keep_the_selected_scene_and_group()
    {
        _doc.Show.Groups.AddRange([new GroupDefinition { Name = "A" }, new GroupDefinition { Name = "B" }]);
        _vm.Entered(); // as after groups were made on the Timeline screen
        _vm.AddSceneCommand.Execute(null);
        _vm.SelectedGroup = _vm.Groups[1];
        _vm.PreviewGroup = true;
        Add("solid");

        _vm.UndoCommand.Execute(null); // every object of the show is a new one now
        Assert.Equal(("B", true), (_vm.SelectedGroup!.Name, _vm.PreviewGroup));
        Assert.Equal(1, _vm.Scenes.IndexOf(_vm.SelectedScene!));

        Assert.True(_doc.Redo(a => a())); // as the Timeline screen does it
        _vm.Entered();
        Assert.Equal(("B", true), (_vm.SelectedGroup!.Name, _vm.PreviewGroup));
        Assert.Equal(1, _vm.Scenes.IndexOf(_vm.SelectedScene!));
        Assert.Same(_doc.Show.Scenes[1], _vm.SelectedScene!.Scene);
    }

    [Fact]
    public void Showing_a_show_is_no_undo_step_and_no_edit()
    {
        var sphere = Add("sphere");
        sphere.Params.First(p => p.Name == "softness").Value = 0;
        sphere.Shell = true; // raises the softness, now and whenever the editor is built: one step with the tick
        Assert.True(((ConstantParam)sphere.Layer.Content.Params["softness"]).Value > 0);
        _vm.UndoCommand.Execute(null);
        Assert.False(((SphereEffect)_vm.SelectedLayer!.Layer.Content).Shell);
        Assert.Equal(0f, ((ConstantParam)_vm.SelectedLayer.Layer.Content.Params["softness"]).Value);
        _vm.RedoCommand.Execute(null);
        Assert.False(_vm.CanRedo);

        _vm.ShowName = "Kept";
        _vm.SaveShowCommand.Execute(null);
        _vm.UndoCommand.Execute(null);
        _vm.SaveShowCommand.Execute(null);
        Assert.False(_doc.IsDirty);
        _settings.DisplayUnit = _settings.DisplayUnit == CoordinateUnit.Percent ? CoordinateUnit.Meters : CoordinateUnit.Percent; // builds the editors again
        Assert.True(_vm.CanRedo); // a new step would have dropped what can be made again
        Assert.False(_doc.IsDirty);
    }

    // ----- final review fixes -----

    [AvaloniaFact]
    public void Key_and_music_range_boxes_read_a_point_as_the_decimal_point_in_German()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Add("ripples");
            var x = _vm.Params.First(p => p.Name == "x");
            x.Kind = ParamKind.Keyframes;
            x.KeysOpen = true;
            var window = new Window { Width = 500, Height = 300, Content = new ParamEditorView { DataContext = x } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            TextBox[] Boxes() => [.. Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBox>().Where(c => c.IsEffectivelyVisible)];
            void Type(TextBox box, string text)
            {
                box.Focus();
                box.Text = text;
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
            }

            var boxes = Boxes();
            Assert.Equal(2, boxes.Length); // time and value of the one key
            Type(boxes[0], "1.5");
            Type(boxes[1], "0.5");
            Assert.Equal((1.5, 0.5), (x.Keys[0].Time, x.Keys[0].Value)); // not 15 and 5
            Assert.Equal("0,5", boxes[1].Text);
            Type(boxes[1], "0,25"); // the comma still works
            Assert.Equal(0.25, x.Keys[0].Value);

            x.Kind = ParamKind.Music;
            Dispatcher.UIThread.RunJobs();
            boxes = Boxes();
            Assert.Equal(2, boxes.Length);
            Type(boxes[0], "0.25");
            Type(boxes[1], "0.75");
            Assert.Equal((0.25, 0.75), (x.MusicMin, x.MusicMax));
            window.Close();
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Add_ball_works_on_a_balls_effect_without_balls()
    {
        var layer = Add("balls");
        var balls = (Balls)layer.Layer.Content;
        balls.RemoveBall(1); // as a show from elsewhere may be: "Colors":[]
        Assert.Empty(balls.Colors);
        Assert.True(layer.AddBallCommand.CanExecute(null));
        layer.AddBallCommand.Execute(null);
        Assert.Single(balls.Colors);
        Assert.Single(layer.Balls);
    }

    [Fact]
    public void A_number_that_is_not_finite_is_not_taken()
    {
        foreach (string text in new[] { "NaN", "Infinity", "-Infinity", "1e40", "1e400" }) // 1e40 is a number, but none a parameter can hold
            Assert.IsType<BindingNotification>(NumberText.Five.ConvertBack(text, typeof(double), null, CultureInfo.InvariantCulture));
        Assert.IsType<BindingNotification>(NumberText.Whole.ConvertBack("1e40", typeof(int), null, CultureInfo.InvariantCulture));

        // And should one get to a parameter anyway, the show keeps what it had: undo and Save go on working.
        Add("solid");
        Brightness.Value = 0.5;
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, 1e40 })
        {
            Brightness.Value = bad;
            Assert.Equal(0.5f, Stored);
        }
        Brightness.Kind = ParamKind.Music;
        var music = _vm.SelectedLayer!.Layer.Content.Params["brightness"];
        Brightness.MusicMax = double.PositiveInfinity;
        Brightness.MusicMin = double.NaN;
        Assert.Equal(music, _vm.SelectedLayer.Layer.Content.Params["brightness"]);

        _time.Advance(TimeSpan.FromSeconds(1));
        Add("chase"); // captures the show for undo
        _vm.ShowName = "Finite";
        _vm.SaveShowCommand.Execute(null);
        Assert.False(_doc.IsDirty);
    }
}
