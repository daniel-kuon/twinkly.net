using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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

/// <summary>The Show screen: effects, scenes, groups, the music strip, the transport and the lanes on one page, over
/// the scene editor and the timeline editor as its two parts.</summary>
public sealed class ShowTests : IAsyncDisposable
{
    private const int Leds = 8;

    /// <summary>Plays nothing; the test says where the music is.</summary>
    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public double PositionSeconds { get; set; }
        public double DurationSeconds => 10;
        public double Volume { get; set; } = 1;
        public bool IsPlaying { get; set; }
        public string? OutputDeviceName => "Speakers";
        public event Action? DeviceChanged { add { } remove { } }

        public void Load(Stream audio, bool loop = false)
        {
            audio.Dispose();
            (IsPlaying, PositionSeconds) = (false, 0);
        }

        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Seek(double seconds) => PositionSeconds = seconds;

        public (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default)
        {
            const int rate = 22050;
            var mono = new float[rate * 10];
            for (int click = rate / 4; click < mono.Length; click += rate / 2)
                for (int i = 0; i < 400; i++)
                    mono[click + i] = MathF.Sin(i * 0.5f) * (1 - i / 400f);
            return (mono, rate);
        }

        public void Dispose() { }
    }

    /// <summary>Connecting does not return before <see cref="ConnectGate"/> completes.</summary>
    private sealed class SlowConnect(VirtualDevice inner) : ILightDevice
    {
        public Task ConnectGate = Task.CompletedTask;
        /// <summary>Switching off does not return before this completes.</summary>
        public Task OffGate = Task.CompletedTask;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            await ConnectGate;
            await inner.ConnectAsync(ct);
        }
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

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-show-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly SlowConnect _slow;
    private readonly FakeAudioPlayer _player = new();
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;
    private readonly ShowDocument _doc;
    private readonly ShowViewModel _show;

    public ShowTests()
    {
        _ws = Workspace.Open(_root);
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        for (int i = 0; i < Leds; i++) inst.Leds[i].Position = new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4);
        _ws.SaveInstallation("a", inst);
        _slow = new SlowConnect(_device);
        _engine = new OutputEngine(new DeviceSession((_, _) => _slow, _time), _time, a => a());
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
        await _doc.Writing.WaitAsync(TimeSpan.FromSeconds(10)); // an autosave on its way holds a file in the folder
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for: " + what);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private (Window Window, ShowView View) Open(double width)
    {
        var view = new ShowView { DataContext = _show };
        var window = new Window { Width = width, Height = 800, Content = view };
        window.Show();
        _show.Entered();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    [AvaloniaFact]
    public async Task Switching_parts_switches_off_what_the_other_part_lit()
    {
        var show = _show;
        show.Entered();
        Assert.Equal(ShowMode.Timeline, show.Mode);
        show.EditedScene = show.Effects.Scenes[0];
        Assert.Equal(ShowMode.Scene, show.Mode);
        Assert.Same(show.Effects.Library, show.Library);
        await Until(() => !show.IsSwitching, "the timeline to be left");
        await show.PlayPauseCommand.ExecuteAsync(null); // plays the scene
        Assert.True(show.Effects.IsPlaying && _engine.IsRunning, show.Status);

        await show.EnterTimelineCommand.ExecuteAsync(null);
        Assert.False(show.Effects.IsPlaying);
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Equal(ShowMode.Timeline, show.Mode);
        Assert.Same(show.Timeline.Library, show.Library);
        Assert.Null(show.EditedScene);
        Assert.False(show.IsSwitching);
    }

    [AvaloniaFact]
    public async Task Two_part_switches_in_a_row_stay_switching_until_both_are_done()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null); // the timeline, on the lights
        Assert.True(show.Timeline.IsOutputOn && _engine.IsRunning, show.Status);
        var gate = new TaskCompletionSource();
        _slow.OffGate = gate.Task; // the lights are slow to go off

        show.EditedScene = show.Effects.Scenes[0];          // the timeline is left: still stopping
        await show.EnterTimelineCommand.ExecuteAsync(null); // and back at once: the scene part has nothing to stop
        Assert.True(show.IsSwitching);
        Assert.True(_engine.IsRunning); // the timeline's lights are not off yet

        gate.SetResult();
        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Equal(ShowMode.Timeline, show.Mode);
    }

    [AvaloniaFact]
    public async Task Entering_scene_mode_switches_off_what_the_timeline_lit()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null); // the timeline
        Assert.True(show.Timeline.IsOutputOn && _engine.IsRunning, show.Status);

        show.EditedScene = show.Effects.Scenes[0];
        Assert.False(show.Timeline.IsOutputOn);
        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Same(show.Effects.Scenes[0], show.EditedScene);
    }

    [Fact]
    public void Undo_in_one_part_refreshes_the_other()
    {
        var show = _show;
        show.EditedScene = show.Effects.Scenes[0];
        show.Effects.SelectedScene!.Name = "Glow";
        show.EnterTimelineCommand.Execute(null);
        Assert.True(show.CanUndo);
        show.UndoCommand.Execute(null);
        Assert.Equal("Scene 1", show.Effects.Scenes[0].Name);
        Assert.Contains(show.Effects.Scenes[0].Scene, _doc.Show.Scenes); // not a stale object
        Assert.False(show.CanUndo);
        Assert.True(show.CanRedo);

        // And the other way round: a track added on the timeline, taken back while a scene is edited.
        show.Timeline.AddTrackCommand.Execute(null);
        Assert.Equal(2, show.Timeline.Tracks.Count);
        show.EditedScene = show.Effects.Scenes[0];
        show.UndoCommand.Execute(null);
        Assert.Single(show.Timeline.Tracks);
        Assert.Same(_doc.Show.Timelines[0].Tracks[0], show.Timeline.Tracks[0].Track);
    }

    [Fact]
    public void The_view_shows_the_active_parts_lights_and_handles()
    {
        var show = _show;
        Assert.NotNull(show.Positions);
        Assert.Same(show.Timeline.Positions, show.Positions);
        Assert.Null(show.Handles);

        show.EditedScene = show.Effects.Scenes[0];
        show.Effects.SelectedEffect = show.Effects.Effects.First(e => e.TypeName == "sphere");
        show.Effects.AddLayerCommand.Execute(null);
        Assert.Same(show.Effects.Positions, show.Positions);
        Assert.NotNull(show.Handles);
        Assert.Equal(show.Effects.Handles, show.Handles);
        Assert.Equal(1f, show.Handles![0].Position.X); // the middle of the 2 m

        show.MoveHandleCommand.Execute(new HandleDrag(0, new Vector3(0.5f, 1f, 0.25f), true, true));
        Assert.Equal(0.25f, ((ConstantParam)show.Effects.SelectedLayer!.Layer.Content.Params["x"]).Value);
        Assert.Equal(0.5f, show.Handles![0].Position.X);
    }

    [AvaloniaFact]
    public async Task The_transport_follows_the_part()
    {
        var show = _show;
        show.Entered();
        Assert.True(show.StepForwardCommand.CanExecute(null) && show.StepBackCommand.CanExecute(null) && show.GoToStartCommand.CanExecute(null));
        show.StepForwardCommand.Execute(null);
        Assert.Equal(show.Timeline.FrameSeconds, show.Timeline.Position, 9);
        show.StepForwardCommand.Execute(null);
        show.StepBackCommand.Execute(null);
        Assert.Equal(show.Timeline.FrameSeconds, show.Timeline.Position, 9);
        show.GoToStartCommand.Execute(null);
        Assert.Equal(0, show.Timeline.Position);
        await Until(() => _engine.IsRunning, "the lights to come on for the playhead");
        Assert.False(show.IsPlaying);

        show.EditedScene = show.Effects.Scenes[0];
        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.False(show.StepForwardCommand.CanExecute(null) || show.StepBackCommand.CanExecute(null) || show.GoToStartCommand.CanExecute(null));
        Assert.Equal("▶", show.PlayGlyph);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(show.IsPlaying, show.Status);
        Assert.Equal("❚❚", show.PlayGlyph);
        await show.PlayPauseCommand.ExecuteAsync(null); // in scene mode the same button stops
        Assert.False(show.IsPlaying);
        Assert.True(_device.IsOff);

        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_engine.IsRunning, show.Status);
        await show.StopCommand.ExecuteAsync(null);
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Equal("▶", show.PlayGlyph);
    }

    [AvaloniaFact]
    public async Task Place_at_playhead_puts_the_edited_scene_on_the_timeline()
    {
        var show = _show;
        show.Entered();
        show.Timeline.SeekCommand.Execute(2.0);
        show.EditedScene = show.Effects.Scenes[0];
        show.Effects.SelectedScene!.Name = "Glow";
        show.Effects.AddLayerCommand.Execute(null); // the second layer
        Assert.Equal(2, show.Effects.Layers.Count);

        await show.PlaceSceneCommand.ExecuteAsync(null);
        Assert.Equal(ShowMode.Timeline, show.Mode);
        Assert.Equal(2, show.Timeline.Clips.Count);
        Assert.All(show.Timeline.Clips, c => Assert.Equal(show.Timeline.Position, c.Start));
        Assert.Equal(2, show.Timeline.Position);
        Assert.Contains("Glow", show.Status);
    }

    [Fact]
    public void Adding_a_scene_edits_it()
    {
        _show.AddSceneCommand.Execute(null);
        Assert.Equal(ShowMode.Scene, _show.Mode);
        Assert.Equal(2, _show.Effects.Scenes.Count);
        Assert.Same(_show.Effects.Scenes[1], _show.EditedScene);
    }

    [Fact]
    public void Where_to_play_is_set_for_both_parts()
    {
        var show = _show;
        var raised = new List<string?>();
        show.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        show.OnLights = false;
        show.In3D = false;
        show.Fps = 20;
        Assert.False(show.Effects.OnLights || show.Timeline.OnLights || show.OnLights);
        Assert.False(show.Effects.In3D || show.Timeline.In3D || show.In3D);
        Assert.Equal((20, 20, 20), (show.Effects.Fps, show.Timeline.Fps, show.Fps));
        Assert.Contains(nameof(show.OnLights), raised);
        Assert.Contains(nameof(show.Fps), raised);
    }

    [AvaloniaFact]
    public async Task Leaving_the_page_stops_both_parts_and_the_calibration()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(show.Timeline.IsOutputOn && _engine.IsRunning, show.Status);
        await show.LeaveAsync();
        Assert.False(_engine.IsRunning);
        Assert.False(show.Timeline.IsOutputOn);
        Assert.True(_device.IsOff);

        show.Entered();
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(show.Music!.Calibration.IsRunning, show.Music.Calibration.Status);
        await show.LeaveAsync();
        Assert.False(show.Music.Calibration.IsRunning);
        Assert.False(_engine.IsRunning);
    }

    [AvaloniaFact]
    public async Task Calibration_from_the_music_flyout_stops_playback_first()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(show.Timeline.IsOutputOn, show.Status);

        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.False(show.Timeline.IsOutputOn);
        Assert.False(show.Timeline.IsPlaying);
        Assert.True(show.Music!.Calibration.IsRunning, show.Music.Calibration.Status);

        await show.PlayPauseCommand.ExecuteAsync(null); // and Play ends the calibration: one thing drives the lights
        Assert.False(show.Music.Calibration.IsRunning);
        Assert.True(show.Timeline.IsOutputOn, show.Status);
        await show.LeaveAsync(); // here, not in Dispose: stopping needs this test's thread
    }

    [AvaloniaFact]
    public void Without_an_installation_the_calibration_says_what_to_do()
    {
        _ws.DeleteInstallation("a");
        _show.Entered();
        Assert.Null(_show.Selected);
        _show.ToggleCalibrationCommand.Execute(null);
        Assert.False(_show.Music!.Calibration.IsRunning);
        Assert.Equal("Pick an installation first (create one on the Installations screen).", _show.Music.Status);
    }

    [Fact]
    public void The_status_line_shows_what_was_said_last()
    {
        var show = _show;
        Assert.Equal(show.Timeline.Status, show.Status);
        show.Effects.SaveShowCommand.Execute(null);
        Assert.StartsWith("Saved", show.Status);
        show.Timeline.GroupSelectionCommand.Execute(null); // nothing is selected: it says so
        Assert.StartsWith("Select the clips", show.Status);
        Assert.Equal(show.Timeline.Status, show.Status);
    }

    [AvaloniaFact]
    public void An_installation_picked_on_the_page_goes_to_both_parts()
    {
        var b = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        _ws.SaveInstallation("b", b);
        var show = _show;
        show.Entered();
        var raised = new List<string?>();
        show.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal("a", show.Selected!.Id);
        show.Selected = show.Installations.Single(i => i.Id == "b");
        Assert.Equal(("b", "b"), (show.Timeline.Selected!.Id, show.Effects.Selected!.Id));
        Assert.Contains(nameof(IInstallationPage.Selected), raised); // the shell shares it on this
    }

    [AvaloniaFact]
    public void When_the_shared_installation_is_gone_both_parts_and_the_picker_take_the_one_that_is_there()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1400, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        var picker = Named<ComboBox>(window, "InstallationPicker");
        Assert.Equal("a", (picker.SelectedItem as InstallationChoice)?.Id);

        shell.NavigateCommand.Execute("Devices");
        Dispatcher.UIThread.RunJobs();
        _ws.SaveInstallation("b", _ws.LoadInstallation("a"));
        _ws.DeleteInstallation("a"); // as the Installations screen does
        shell.NavigateCommand.Execute("Show"); // the picker lets go of "a" while the list is read again
        Dispatcher.UIThread.RunJobs();

        var show = shell.ShowPage!;
        Assert.Equal(("b", "b"), (show.Timeline.Selected?.Id, show.Effects.Selected?.Id));
        Assert.Equal("b", (picker.SelectedItem as InstallationChoice)?.Id);
        Assert.NotNull(show.Positions);
    }

    [AvaloniaFact]
    public void The_show_screen_renders_with_the_transport_right_above_the_lanes()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1400, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(window.GetVisualDescendants().OfType<ShowView>());
        Assert.Single(view.GetVisualDescendants().OfType<PointCloudView>());
        Assert.Single(view.GetVisualDescendants().OfType<TimelineLanes>());
        Assert.Single(view.GetVisualDescendants().OfType<EffectLibraryView>());
        Control transport = Named<Control>(view, "Transport"), lanes = Named<Control>(view, "LanesHost");
        Assert.Equal(Grid.GetRow(transport) + 1, Grid.GetRow(lanes));
        Assert.Same(transport.Parent, lanes.Parent);
        Assert.Equal(["|◀", "◀|", "▶", "|▶", "■"], transport.GetVisualDescendants().OfType<Button>().Where(b => b.GetType() == typeof(Button)).Select(b => b.Content as string));
        Assert.True(Named<Control>(view, "LeftPanel").IsEffectivelyVisible && Named<Control>(view, "RightPanel").IsEffectivelyVisible);
        Assert.True(transport.Bounds.Bottom <= lanes.Bounds.Top + 0.5);

        // The help marker of the lanes stands at the end of the transport, not a paragraph across the screen.
        var help = transport.GetVisualDescendants().OfType<Help>().Single();
        Assert.Contains("**Space** play or pause", help.Text);
        Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text?.StartsWith("Top band") == true);
    }

    [AvaloniaFact]
    public async Task Show_keys_move_the_playhead_only_outside_text_boxes()
    {
        var (window, view) = Open(1400);
        var timeline = _show.Timeline;
        var lanes = view.GetVisualDescendants().OfType<TimelineLanes>().Single();
        Assert.True(lanes.Focus());

        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal(timeline.FrameSeconds, timeline.Position, 9);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal(timeline.FrameSeconds + 1, timeline.Position, 9); // no beats: a second
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Assert.Equal(0, timeline.Position, 9);

        // In a text box the keys are the text box's.
        var search = view.GetVisualDescendants().OfType<EffectLibraryView>().Single().GetVisualDescendants().OfType<TextBox>().First();
        Assert.True(search.Focus());
        timeline.SetLoopRange(2, 5);
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, timeline.Position);
        Assert.False(_show.IsPlaying);
        Assert.NotNull(timeline.LoopRange);

        // Esc in the lanes clears the loop selection.
        Assert.True(lanes.Focus());
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.Null(timeline.LoopRange);

        // Space on a button that has the focus presses that button.
        var stop = Named<Control>(view, "Transport").GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "■");
        Assert.True(stop.Focus());
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(_show.IsPlaying || timeline.IsOutputOn);

        // While a scene is edited there is no playhead to step.
        _show.EditedScene = _show.Effects.Scenes[0];
        await Until(() => !_show.IsSwitching, "the timeline to be left");
        Dispatcher.UIThread.RunJobs();
        Named<Control>(view, "Transport").GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyEnabled).Focus();
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Assert.Equal(0, timeline.Position);
        window.Close();
    }

    [AvaloniaFact]
    public void Keys_move_and_delete_the_selected_clips_also_in_a_group()
    {
        var (window, view) = Open(1400);
        var timeline = _show.Timeline;
        var lanes = view.GetVisualDescendants().OfType<TimelineLanes>().Single();
        void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None) => window.KeyPressQwerty(key, modifiers);
        timeline.OnLights = false;
        timeline.SelectedEffect = timeline.Effects.First(e => e.TypeName == "solid");
        timeline.AddClipCommand.Execute(null);
        timeline.GroupSelectionCommand.Execute(null);
        timeline.EditGroupCommand.Execute(null);
        timeline.Length = 5;
        timeline.Select(timeline.Clips.Single());
        Assert.True(lanes.Focus());
        double at = timeline.Position;

        Press(PhysicalKey.ArrowRight);
        Assert.Equal(timeline.FrameSeconds, timeline.Clips[0].Clip.Start, 9);
        Press(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal(timeline.FrameSeconds + 1, timeline.Clips[0].Clip.Start, 9);
        Assert.Equal(at, timeline.Position); // the playhead stays

        // In a text box the keys are the text box's.
        Assert.True(view.GetVisualDescendants().OfType<EffectLibraryView>().Single().GetVisualDescendants().OfType<TextBox>().First().Focus());
        Press(PhysicalKey.Delete);
        Assert.Single(timeline.Clips);

        Assert.True(lanes.Focus());
        Press(PhysicalKey.Delete);
        Assert.Empty(timeline.Clips);
        Assert.NotNull(timeline.EditingGroup);
        Press(PhysicalKey.Delete); // nothing left to delete
        Press(PhysicalKey.ArrowRight); // nothing selected: the playhead again
        Assert.Equal(at + timeline.FrameSeconds, timeline.Position, 9);
        timeline.UndoCommand.Execute(null);
        Assert.Single(timeline.Clips);
        window.Close();
    }

    [AvaloniaFact]
    public void A_double_click_opens_a_clip_group()
    {
        var (window, view) = Open(1400);
        var timeline = _show.Timeline;
        var lanes = view.GetVisualDescendants().OfType<TimelineLanes>().Single();
        timeline.OnLights = false;
        timeline.SelectedEffect = timeline.Effects.First(e => e.TypeName == "solid");
        timeline.AddClipCommand.Execute(null);
        DoubleClick(0);
        Assert.Null(timeline.EditingGroup); // no group
        timeline.GroupSelectionCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        DoubleClick(timeline.Clips.Single().TrackIndex);
        Assert.Same(timeline.Groups.Single().Definition, timeline.EditingGroup);
        double start = timeline.Clips.Single().Start;
        window.MouseMove(At(0, 300)); // the press that opened it drags nothing
        Assert.Equal(start, timeline.Clips.Single().Start);
        window.Close();

        Point At(int track, double x) => lanes.TranslatePoint(new Point(x, 56 + 40 * track + 20), window)!.Value;
        void DoubleClick(int track)
        {
            for (int i = 0; i < 2; i++)
            {
                window.MouseDown(At(track, 40), MouseButton.Left);
                window.MouseUp(At(track, 40), MouseButton.Left);
            }
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_press_in_the_lanes_ends_scene_editing()
    {
        var (window, view) = Open(1400);
        _show.EditedScene = _show.Effects.Scenes[0];
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ShowMode.Scene, _show.Mode);
        var lanes = view.GetVisualDescendants().OfType<TimelineLanes>().Single();
        var at = lanes.TranslatePoint(new Point(200, 70), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ShowMode.Timeline, _show.Mode);
        window.Close();
    }

    [AvaloniaFact]
    public void The_right_panel_shows_the_layers_of_a_scene_or_the_clip_of_the_timeline()
    {
        var (window, view) = Open(1400);
        List<string?> Headings() => [.. Named<Control>(view, "RightPanel").GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("h")).Select(t => t.Text)];
        _show.Timeline.AddClipCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Clip", Headings());
        Assert.DoesNotContain("Layers (bottom first)", Headings());

        _show.EditedScene = _show.Effects.Scenes[0];
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Layers (bottom first)", Headings());
        Assert.DoesNotContain("Clip", Headings());
        Assert.Single(view.GetVisualDescendants().OfType<LayerEditorView>(), e => e.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void A_narrow_window_keeps_the_panels_behind_buttons()
    {
        var (window, view) = Open(600);
        Control left = Named<Control>(view, "LeftPanel"), right = Named<Control>(view, "RightPanel");
        Assert.False(left.IsEffectivelyVisible);
        Assert.False(right.IsEffectivelyVisible);
        Assert.True(view.GetVisualDescendants().OfType<TimelineLanes>().Single().IsEffectivelyVisible);
        var toggles = Named<Control>(view, "Transport").GetVisualDescendants().OfType<ToggleButton>().Where(t => t is not CheckBox).ToList();
        Assert.Equal(["Effects", "Properties"], toggles.Select(t => t.Content as string));
        Assert.All(toggles, t => Assert.True(t.IsEffectivelyVisible));

        _show.LeftOpen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(left.IsEffectivelyVisible);
        Assert.False(right.IsEffectivelyVisible);
        _show.RightOpen = true; // one at a time: they would cover each other
        Dispatcher.UIThread.RunJobs();
        Assert.False(_show.LeftOpen);
        Assert.True(right.IsEffectivelyVisible);
        Assert.False(left.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Stop_ends_a_running_calibration_too()
    {
        var show = _show;
        show.Entered();
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(show.Music!.Calibration.IsRunning && _engine.IsRunning, show.Music.Calibration.Status);

        await show.StopCommand.ExecuteAsync(null); // "Stop: lights off" means every light this screen lit
        Assert.False(show.Music.Calibration.IsRunning);
        Assert.False(_player.IsPlaying);
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
    }

    [AvaloniaFact]
    public async Task A_part_that_starts_the_lights_ends_the_calibration_and_stopping_the_calibration_then_leaves_them_on()
    {
        var show = _show;
        show.Entered();
        var calibration = show.Music!.Calibration;

        // A scene's layer preview.
        show.EditedScene = show.Effects.Scenes[0];
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(calibration.IsRunning, calibration.Status);
        await show.Effects.PreviewCommand.ExecuteAsync(null);
        Assert.False(calibration.IsRunning);
        Assert.False(_player.IsPlaying); // the beeps
        Assert.True(show.Effects.IsPlaying && _engine.IsRunning, show.Status);
        await calibration.StopAsync(); // as "Stop calibration" pressed late: it is not the calibration's output any more
        await show.ToggleCalibrationCommand.ExecuteAsync(null); // starts it again, after stopping the preview
        Assert.False(show.Effects.IsPlaying);
        Assert.True(calibration.IsRunning, calibration.Status);

        // A click in the scene's effect list.
        await show.Effects.PreviewEffect(show.Effects.Effects[0]);
        Assert.False(calibration.IsRunning);
        Assert.True(show.Effects.IsPlaying && _engine.IsRunning, show.Status);
        await show.StopCommand.ExecuteAsync(null);

        // A click in the timeline's effect list, with the calibration running.
        await show.EnterTimelineCommand.ExecuteAsync(null);
        show.Timeline.SeekCommand.Execute(3.0);
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(calibration.IsRunning, calibration.Status);
        await show.Timeline.PreviewEffect(show.Timeline.Effects[0]);
        Assert.False(calibration.IsRunning);
        Assert.True(show.Timeline.IsOutputOn && _engine.IsRunning, show.Status);
        await calibration.StopAsync();
        Assert.True(_engine.IsRunning); // the preview's lights stay
        Assert.Equal(3, show.Timeline.Position);
        await show.LeaveAsync(); // here, not in Dispose: stopping needs this test's thread
    }

    [AvaloniaFact]
    public async Task A_part_that_starts_while_the_calibration_is_still_connecting_keeps_its_lights()
    {
        var show = _show;
        show.Entered();
        show.EditedScene = show.Effects.Scenes[0];
        var calibration = show.Music!.Calibration;
        var gate = new TaskCompletionSource();
        _slow.ConnectGate = gate.Task;
        var calibrating = show.ToggleCalibrationCommand.ExecuteAsync(null); // the devices do not answer yet
        Assert.True(calibration.IsRunning);
        Assert.False(calibrating.IsCompleted);

        var preview = show.Effects.PreviewCommand.ExecuteAsync(null); // meanwhile a layer preview is started
        Assert.False(calibration.IsRunning);
        var second = new TaskCompletionSource();
        _slow.ConnectGate = second.Task; // the preview's own connect takes a while too
        gate.SetResult();
        await calibrating; // its start returns now, while the preview is connecting
        Assert.False(preview.IsCompleted);
        second.SetResult();
        await preview;

        Assert.True(show.Effects.IsPlaying, show.Status);
        Assert.True(_engine.IsRunning, show.Status); // the calibration's late start did not switch the preview off
        Assert.False(_player.IsPlaying); // no beeps
        Assert.False(calibration.IsRunning);
        var before = show.Colors;
        var sw = Stopwatch.StartNew();
        while (ReferenceEquals(show.Colors, before))
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "The preview draws no frame: " + show.Status);
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        await show.LeaveAsync();
    }

    [AvaloniaFact]
    public async Task A_part_that_plays_in_the_3D_view_only_switches_the_calibrations_lights_off()
    {
        var show = _show;
        show.Entered();
        show.OnLights = false;
        var calibration = show.Music!.Calibration;
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(calibration.IsRunning && _engine.IsRunning, calibration.Status);

        await show.PlayPauseCommand.ExecuteAsync(null); // plays on its own engine: nobody takes the shared one over
        Assert.True(show.Timeline.IsOutputOn, show.Status);
        Assert.False(calibration.IsRunning);
        await Until(() => !_engine.IsRunning, "the calibration's lights to go off");
        Assert.True(_device.IsOff);
        await show.StopCommand.ExecuteAsync(null);

        // The same for a click in a scene's effect list.
        show.EditedScene = show.Effects.Scenes[0];
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(calibration.IsRunning && _engine.IsRunning, calibration.Status);
        await show.Effects.PreviewEffect(show.Effects.Effects[0]);
        Assert.True(show.Effects.IsPlaying, show.Status);
        Assert.False(calibration.IsRunning);
        await Until(() => !_engine.IsRunning, "the calibration's lights to go off");
        Assert.True(_device.IsOff);
        await show.LeaveAsync();
    }

    [AvaloniaFact]
    public async Task A_part_that_fails_to_start_switches_the_calibrations_lights_off()
    {
        var show = _show;
        show.Entered();
        var calibration = show.Music!.Calibration;
        await show.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(calibration.IsRunning && _engine.IsRunning, calibration.Status);

        _ws.DeleteInstallation("a"); // the start fails before it reaches the engine
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.False(show.Timeline.IsOutputOn, show.Status);
        Assert.False(calibration.IsRunning);
        await Until(() => !_engine.IsRunning, "the calibration's lights to go off");
        Assert.True(_device.IsOff);
    }

    [AvaloniaFact]
    public async Task Stop_and_leaving_switch_off_lights_nobody_owns_any_more()
    {
        var show = _show;
        show.Entered();
        var inst = _ws.LoadInstallation("a");
        await _engine.StartAsync(inst, new Show());
        _engine.Play(TestPattern.White);
        await show.StopCommand.ExecuteAsync(null);
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);

        await _engine.StartAsync(inst, new Show());
        _engine.Play(TestPattern.White);
        await show.LeaveAsync();
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
    }

    [AvaloniaFact]
    public async Task A_calibration_started_again_while_the_abandoned_one_still_connects_runs()
    {
        var calibration = _show.Music!.Calibration;
        var inst = _ws.LoadInstallation("a");
        var gate = new TaskCompletionSource();
        _slow.ConnectGate = gate.Task;
        var first = calibration.StartAsync(inst); // the devices do not answer yet
        calibration.Abandon();
        var second = calibration.StartAsync(inst);
        Assert.True(calibration.IsRunning);
        _slow.ConnectGate = Task.CompletedTask;
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.True(calibration.IsRunning, calibration.Status);
        Assert.True(_engine.IsRunning && _player.IsPlaying, calibration.Status);
        Assert.StartsWith("High beep", calibration.Status);
        await calibration.StopAsync();
        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
    }

    [AvaloniaFact]
    public async Task While_a_part_is_still_stopping_the_top_bars_picker_is_off()
    {
        var show = _show;
        var shell = new ShellViewModel([show], new StartupInfo(), _engine, settings: _settings);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(shell.CanPickInstallation);
        var raised = new List<bool>();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(shell.CanPickInstallation)) raised.Add(shell.CanPickInstallation);
        };

        var gate = new TaskCompletionSource();
        _slow.OffGate = gate.Task; // the timeline's lights are still going off while this is looked at
        show.EditedScene = show.Effects.Scenes[0];
        Assert.True(show.IsSwitching);
        Assert.False(shell.CanPickInstallation);
        gate.SetResult();
        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.True(shell.CanPickInstallation);
        Assert.Equal([false, true], raised);
        await show.LeaveAsync();
    }

    [AvaloniaFact]
    public async Task A_screen_entered_during_a_part_switch_is_entered_when_the_part_that_was_left_is_off()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null);
        var gate = new TaskCompletionSource();
        _slow.OffGate = gate.Task; // the timeline's lights are still going off while this is looked at
        show.EditedScene = show.Effects.Scenes[0];
        Assert.True(show.IsSwitching);
        _ = show.LeaveAsync(); // to another screen and back at once
        _ws.SaveInstallation("b", _ws.LoadInstallation("a"));
        show.Entered();
        Assert.Single(show.Installations); // nothing is read yet: the timeline's lights are still going off
        gate.SetResult();

        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.Equal(2, show.Installations.Count);
        Assert.Equal(2, show.Timeline.Installations.Count);
        Assert.False(_engine.IsRunning);
        await show.LeaveAsync();
    }

    [AvaloniaFact]
    public void Ctrl_Z_and_Ctrl_Y_work_with_the_focus_on_the_top_bar()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1400, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        var timeline = shell.ShowPage!.Timeline;
        int tracks = timeline.Current!.Tracks.Count;
        timeline.AddTrackCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        var undo = Named<StackPanel>(window, "UndoBar").GetVisualDescendants().OfType<Button>().First();
        Assert.True(undo.Focus()); // as after a click on it
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal(tracks, timeline.Current!.Tracks.Count);
        window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
        Assert.Equal(tracks + 1, timeline.Current!.Tracks.Count);

        shell.NavigateCommand.Execute("Devices"); // another screen: the keys are not the show's
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "Nav").Focus();
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal(tracks + 1, timeline.Current!.Tracks.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_timeline_paused_in_the_3D_view_only_does_not_speak_of_lights()
    {
        var show = _show;
        show.Entered();
        show.OnLights = false;
        await show.PlayPauseCommand.ExecuteAsync(null);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.Equal("Paused.", show.Status);
        await show.LeaveAsync();
    }

    [AvaloniaFact]
    public void The_track_is_headed_once()
    {
        var view = new ShowView { DataContext = _show };
        var window = new Window { Width = 1400, Height = 800, Content = view };
        window.Show();
        _show.Entered();
        _show.Timeline.SelectedTrack = _show.Timeline.Tracks[0];
        Dispatcher.UIThread.RunJobs();
        var headings = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && (t.Text == "Track" || t.Text?.StartsWith("Track:") == true)).Select(t => t.Text).ToList();
        Assert.Equal(["Track"], headings);
        _show.Timeline.AddClipCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        headings = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && (t.Text == "Track" || t.Text?.StartsWith("Track:") == true)).Select(t => t.Text).ToList();
        Assert.Equal(["Track"], headings); // the name is in its box: the blending section is "Blend and look"
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Blend and look");
        window.Close();
    }

    [AvaloniaFact]
    public void Timeline_properties_show_the_track_then_the_clip_then_the_effect()
    {
        SectionMemory.Forget();
        var (window, view) = Open(1400);
        _show.Timeline.AddClipCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var right = Named<Control>(view, "RightPanel");
        double Top(Control c) => c.TranslatePoint(default, window)!.Value.Y;
        var editors = right.GetVisualDescendants().OfType<LayerEditorView>().Where(e => e.IsEffectivelyVisible).ToList();
        Assert.Equal([EditorPart.Track, EditorPart.Effect], editors.Select(e => e.Part));
        var masks = right.GetVisualDescendants().OfType<Expander>().Single(e => e.IsEffectivelyVisible && SectionMemory.GetKey(e) == "Masks");
        var titles = right.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Classes.Contains("title")).ToList();
        var title = Assert.Single(titles); // the Track part shows no title
        Assert.Same(editors[1], title.FindAncestorOfType<LayerEditorView>());
        Control[] order = [Named<Control>(view, "TrackHeading"), Named<Control>(view, "TrackName"), masks, Named<Control>(view, "ClipHeading"), title];
        Assert.True(order.Zip(order.Skip(1)).All(p => Top(p.First) < Top(p.Second)), string.Join(", ", order.Select(Top)));
        window.Close();
    }

    [AvaloniaFact]
    public void Scenes_and_clip_groups_start_folded()
    {
        SectionMemory.Forget();
        var (window, view) = Open(1400);
        Assert.False(Named<Expander>(view, "ScenesSection").IsExpanded);
        Assert.False(Named<Expander>(view, "ClipGroupsSection").IsExpanded);
        window.Close();
    }

    /// <summary>The Show screen in the app's frame (navigation, top bar) at this size.</summary>
    private (Window Window, ShowView View) InShell(double width, double height)
    {
        PageViewModel[] pages = [new("Devices", "Setup"), new("Installations", "Setup"), new("Scan"), _show, new("Bake", "Output"), new("Backup", "Output"), new("Settings")];
        var shell = new ShellViewModel(pages, new StartupInfo(), _engine, _doc, settings: _settings);
        var window = new Window { Width = width, Height = height, Content = new MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        return (window, window.GetVisualDescendants().OfType<ShowView>().Single());
    }

    private static List<ToggleButton> PanelButtons(ShowView view) =>
        [.. Named<Control>(view, "Transport").GetVisualDescendants().OfType<ToggleButton>().Where(t => t is not CheckBox && t.IsEffectivelyVisible)];

    [AvaloniaFact]
    public void At_1100_wide_properties_stay_docked_and_effects_fold()
    {
        var (window, view) = InShell(1100, 760);
        Control left = Named<Control>(view, "LeftPanel"), right = Named<Control>(view, "RightPanel");
        Assert.True(right.IsEffectivelyVisible);
        Assert.Equal(320, right.Bounds.Width);
        Assert.False(left.IsEffectivelyVisible);
        Assert.Equal(["Effects"], PanelButtons(view).Select(t => t.Content as string));

        _show.LeftOpen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(left.IsEffectivelyVisible);
        Assert.True(right.IsEffectivelyVisible);
        Assert.True(left.TranslatePoint(new Point(left.Bounds.Width, 0), window)!.Value.X <= right.TranslatePoint(default, window)!.Value.X + 0.5); // over the middle, not over the properties
        window.Close();
    }

    [AvaloniaFact]
    public void Below_760_both_panels_fold()
    {
        var (window, view) = InShell(860, 760);
        Assert.False(Named<Control>(view, "LeftPanel").IsEffectivelyVisible);
        Assert.False(Named<Control>(view, "RightPanel").IsEffectivelyVisible);
        Assert.Equal(["Effects", "Properties"], PanelButtons(view).Select(t => t.Content as string));
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_paused_timeline_says_so()
    {
        var show = _show;
        show.Entered();
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.StartsWith("Playing", show.Status);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.Equal("Paused. The lights hold the playhead's frame.", show.Status);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.StartsWith("Playing", show.Status);
        show.StepForwardCommand.Execute(null); // a frame step pauses
        Assert.StartsWith("Paused", show.Status);
        await show.StopCommand.ExecuteAsync(null);
        Assert.StartsWith("Stopped", show.Status);
    }

    [AvaloniaFact]
    public async Task After_a_calibration_the_timeline_plays_on_from_its_playhead()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        var show = _show;
        show.Entered();
        await show.Timeline.LoadMusicAsync(song);
        show.Timeline.SeekCommand.Execute(4.0);
        await show.ToggleCalibrationCommand.ExecuteAsync(null); // the beeps take the player
        Assert.True(show.Music!.Calibration.IsRunning, show.Music.Calibration.Status);

        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.False(show.Music.Calibration.IsRunning);
        Assert.True(show.Timeline.IsPlaying && _player.IsPlaying, show.Status);
        Assert.Equal(4, _player.PositionSeconds); // the song is back, where the playhead is
        Assert.Equal(4, show.Timeline.Position);
        await show.LeaveAsync(); // here, not in Dispose: stopping needs this test's thread
    }

    [AvaloniaFact]
    public void Both_parts_notices_show_together()
    {
        var show = _show;
        show.Entered();
        Assert.Null(show.Notice);
        _doc.Show.Scenes[0].Layers[0].Mask = new DeviceGroupMask("Roof"); // as a show made for another installation
        show.Effects.SyncShow();
        Assert.Contains("'Roof'", show.Notice);

        // The timeline finds something else, then finds it gone: the scene part's notice stays through both.
        _doc.Show.Timelines[0].Tracks[0].Clips.Add(new Clip { Duration = 1, Content = new GroupInstanceEffect { DefinitionId = "gone" } });
        show.Timeline.AddTrackCommand.Execute(null);
        show.Timeline.RemoveTrackCommand.Execute(null); // validates
        Assert.Contains("'Roof'", show.Notice);
        Assert.Contains("a group that is not in the show", show.Notice);
        _doc.Show.Timelines[0].Tracks[0].Clips.Clear();
        show.Timeline.AddTrackCommand.Execute(null);
        show.Timeline.RemoveTrackCommand.Execute(null);
        Assert.Contains("'Roof'", show.Notice);
        Assert.DoesNotContain("a group that is not in the show", show.Notice);
    }

    [AvaloniaFact]
    public async Task Undo_waits_while_a_part_is_still_switching_its_lights_off()
    {
        var show = _show;
        show.Entered();
        show.Timeline.AddTrackCommand.Execute(null);
        Assert.True(show.CanUndo);
        await show.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_engine.IsRunning, show.Status);
        var during = new List<bool>();
        show.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(show.IsSwitching) && show.IsSwitching) during.Add(show.CanUndo || show.PlayPauseCommand.CanExecute(null));
        };
        show.EditedScene = show.Effects.Scenes[0];
        await Until(() => !show.IsSwitching, "the timeline to be left");
        Assert.Equal([false], during);
        Assert.True(show.CanUndo && show.PlayPauseCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void A_narrow_windows_panel_is_opened_and_closed_with_buttons_that_stay_in_reach()
    {
        var (window, view) = Open(600);
        void Click(Control c)
        {
            Assert.True(c.IsEffectivelyVisible, "not visible: " + (c as ContentControl)?.Content);
            var at = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
            Assert.Same(c, (window.InputHitTest(at) as Visual)?.FindAncestorOfType<ToggleButton>(includeSelf: true)); // nothing lies over it
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        ToggleButton Open_(string text) => Named<Control>(view, "Transport").GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Content as string == text);
        ToggleButton Close(string panel) => Named<Control>(view, panel).GetVisualDescendants().OfType<ToggleButton>().Single(t => t.Content as string == "Close");

        Click(Open_("Properties"));
        Assert.True(_show.RightOpen && Named<Control>(view, "RightPanel").IsEffectivelyVisible);
        Click(Close("RightPanel"));
        Assert.False(_show.RightOpen || Named<Control>(view, "RightPanel").IsEffectivelyVisible);
        Click(Open_("Effects"));
        Assert.True(_show.LeftOpen && Named<Control>(view, "LeftPanel").IsEffectivelyVisible);
        Click(Close("LeftPanel"));
        Assert.False(_show.LeftOpen || Named<Control>(view, "LeftPanel").IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void A_wide_window_has_no_panel_buttons()
    {
        var (window, view) = Open(1400);
        var toggles = Named<Control>(view, "Transport").GetVisualDescendants().OfType<ToggleButton>().Where(t => t is not CheckBox).ToList();
        Assert.Equal(2, toggles.Count);
        Assert.All(toggles, t => Assert.False(t.IsEffectivelyVisible));
        Assert.DoesNotContain(view.GetVisualDescendants().OfType<ToggleButton>(), t => t.Content as string == "Close" && t.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task The_music_strip_waveform_seeks_the_timeline()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _show.Timeline.LoadMusicAsync(song);
        Assert.NotNull(_show.Timeline.Music);
        var (window, view) = Open(1400);
        await _show.Timeline.MusicAttached; // entering asks for the music again and does not wait for it

        var strip = Named<Control>(view, "MusicStrip");
        var wave = strip.GetVisualDescendants().OfType<WaveformView>().Single();
        Assert.Same(_show.Timeline.Music!.WaveformPeaks, wave.Peaks);
        Assert.Same(_show.Timeline.Music.Beats, wave.Beats);
        Assert.Contains(strip.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "song.wav");

        wave.SeekCommand!.Execute(4.0);
        Assert.Equal(4, _show.Timeline.Position);
        Assert.Equal(4, _player.PositionSeconds);
        Assert.Equal(4, wave.Position);
        window.Close();
    }

    [AvaloniaFact]
    public void The_top_bar_has_undo_on_the_show_page_only()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1400, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        var bar = Named<StackPanel>(window, "UndoBar");
        Button Undo() => bar.Children.OfType<Button>().First();

        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        Assert.True(bar.IsEffectivelyVisible);
        Assert.False(Undo().IsEffectivelyEnabled);
        shell.ShowPage!.Effects.AddLayerCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Undo().IsEffectivelyEnabled);
        Undo().Command!.Execute(null);
        Assert.Single(shell.ShowPage.Effects.Layers);
        Assert.Equal("Undo (Ctrl+Z), up to 50 steps", ToolTip.GetTip(Undo()));

        shell.NavigateCommand.Execute("Bake");
        Dispatcher.UIThread.RunJobs();
        Assert.False(bar.IsEffectivelyVisible);
        Assert.True(shell.HasShowFile);
    }

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;

    /// <summary>Not a test: draws the Show screen with a demo show and saves it as a PNG, to look at the layout.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_show_screen</c>.</summary>
    [AvaloniaFact]
    public async Task Screenshot_of_the_show_screen()
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshot.");
        string png = TestAppBuilder.ShotPath("2026-12-22-ui-restructure", "show-screen.png");

        // A tree: 300 LEDs winding up a cone.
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

        var timeline = _show.Timeline;
        _show.Effects.ShowName = "Jingle Bells demo";
        string song = Path.Combine(_root, "Jingle Bells.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await timeline.LoadMusicAsync(song);
        void Clip(string effect, double start, double length, int track)
        {
            while (timeline.Tracks.Count <= track) timeline.AddTrackCommand.Execute(null);
            timeline.SelectTrack(track);
            timeline.SelectedEffect = timeline.Effects.First(e => e.TypeName == effect);
            timeline.SeekCommand.Execute(start);
            timeline.AddClipCommand.Execute(null);
            timeline.SelectedClip!.Duration = length;
        }
        Clip("fire", 0, 9, 0);
        Clip("chase", 0, 4, 1);
        Clip("sparkle", 5, 4, 2);
        Clip("sphere", 2, 5, 1);
        timeline.Length = 10;
        timeline.SetLoopRange(6, 8);
        timeline.SeekCommand.Execute(3.5);

        // The frame at the playhead, in the 3D view only.
        _show.OnLights = false;
        await _show.PlayPauseCommand.ExecuteAsync(null);
        await _show.PlayPauseCommand.ExecuteAsync(null); // paused: the view holds the frame
        var sw = Stopwatch.StartNew();
        while (_show.Colors == null && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();

        // With the real font the timeline's buttons are on one line at this size.
        var bar = Named<WrapPanel>(window, "TimelineBar");
        Assert.Single(bar.Children.Where(c => c.IsVisible).Select(c => Math.Round(c.Bounds.Y + c.Bounds.Height / 2)).Distinct());

        Save(png);

        // The property panel: a Balls clip with the first ball's radius on keys, scrolled to that ball.
        Clip("balls", 6, 3, 3);
        var radius = timeline.Editor!.Balls[0].Params.First(p => p.Label == "Radius");
        radius.Kind = ParamKind.Keyframes;
        radius.AddKeyCommand.Execute(null);
        radius.AddKeyCommand.Execute(null);
        (radius.Keys[1].Time, radius.Keys[1].Value, radius.Keys[1].Easing) = (1.2, 0.6, Easing.EaseInOut);
        (radius.Keys[2].Time, radius.Keys[2].Easing) = (2.8, Easing.Hold);
        radius.SelectedKey = radius.Keys[1];
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<Expander>().First(e => SectionMemory.GetKey(e) == "Ball 1").BringIntoView();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Save(Path.Combine(Path.GetDirectoryName(png)!, "properties.png"));

        void Save(string file)
        {
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
            frame.Save(file);
#pragma warning restore CS0618
            Assert.True(new FileInfo(file).Length > 10_000, "The picture is empty: " + file);
        }
        await _show.LeaveAsync();
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_part_that_fails_to_open_after_a_switch_says_so()
    {
        var show = _show;
        show.Entered();
        await Until(() => !show.IsSwitching, "the screen to be entered");
        bool armed = false;
        show.Effects.PropertyChanged += (_, _) => { if (armed && !show.IsSwitching) throw new InvalidOperationException("the part\nbroke " + new string('x', 200)); };
        await Task.Yield();

        armed = true;
        show.EditedScene = show.Effects.Scenes[0];
        await Until(() => show.Notice != null || !show.IsSwitching && show.Mode == ShowMode.Scene, "the part to be entered");
        armed = false;

        Assert.NotNull(show.Notice);
        Assert.StartsWith($"'{show.Title}' could not be opened: the part broke", show.Notice);
        Assert.InRange(show.Notice.Length, 1, 120);
        Assert.DoesNotContain('\n', show.Notice);
    }

    private sealed class ThrowingPicker : IFilePicker
    {
        public Task<string?> PickMusicAsync() => throw new InvalidDataException("'song\n.mp3' is larger than 512 MB. " + new string('x', 300));
        public Task<Stream?> OpenPackageAsync() => Task.FromResult<Stream?>(null);
        public Task<Stream?> SavePackageAsync(string suggestedName) => Task.FromResult<Stream?>(null);
    }

    [Fact]
    public async Task A_music_file_that_cannot_be_opened_says_so_in_one_short_line()
    {
        var doc = new ShowDocument(_ws, _time, a => a());
        var music = new MusicViewModel(_ws, _settings, _player, new CalibrationViewModel(_ws, _settings, _player, _engine, a => a()), a => a());
        var timeline = new TimelineViewModel(_ws, _settings, _engine, music, _player, new ThrowingPicker(), _time, a => a(), doc);

        await timeline.OpenMusicCommand.ExecuteAsync(null);

        Assert.InRange(timeline.Status.Length, 1, 120);
        Assert.DoesNotContain('\n', timeline.Status);
        Assert.EndsWith("…", timeline.Status);
    }
}
