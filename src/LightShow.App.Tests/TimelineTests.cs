using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class TimelineTests : IDisposable
{
    private const int Leds = 8;
    private const double Fps = 4;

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

        public string? PlayFails;
        public void Play() => IsPlaying = PlayFails == null ? true : throw new InvalidOperationException(PlayFails);
        public void Pause() => IsPlaying = false;
        public void Seek(double seconds) => PositionSeconds = seconds;

        /// <summary>Whatever the file holds: ten seconds with a click every half second.</summary>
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

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-timeline-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly FakeAudioPlayer _player = new();
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;
    private readonly ShowDocument _doc;
    private readonly TimelineViewModel _vm;

    public TimelineTests()
    {
        _ws = Workspace.Open(_root);
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        for (int i = 0; i < Leds; i++) inst.Leds[i].Position = new Vector3(i % 2, i / 2 % 2, i / 4);
        _ws.SaveInstallation("a", inst);
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
        var music = new MusicViewModel(_ws, _settings, _player, new CalibrationViewModel(_ws, _settings, _player, _engine, a => a()), a => a());
        _doc = new ShowDocument(_ws, new FakeTimeProvider(), a => a()); // saved and opened from the top bar, not by the timeline
        _vm = new TimelineViewModel(_ws, _settings, _engine, music, _player, null, _time, a => a(), _doc) { Fps = Fps };
    }

    public void Dispose()
    {
        _vm.StopCommand.ExecuteAsync(null).Wait();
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

    /// <summary>Switches the output on with the playhead standing still.</summary>
    private async Task Start()
    {
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsOutputOn, _vm.Status);
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.False(_vm.IsPlaying);
    }

    /// <summary>Lets one frame time pass and returns the red of the first LED in the frame it brings.</summary>
    private async Task<float> Step()
    {
        var before = _vm.Colors;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !ReferenceEquals(_vm.Colors, before), "the next frame");
        return _vm.Colors![0].R;
    }

    /// <summary>What the lights show with the playhead at <paramref name="seconds"/>: the red of the first LED.</summary>
    private Task<float> At(double seconds)
    {
        _vm.SeekCommand.Execute(seconds);
        return Step();
    }

    /// <summary>A white-ish solid clip (red = its brightness) of two seconds at <paramref name="start"/>.</summary>
    private ClipViewModel Solid(double start)
    {
        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == "solid");
        _vm.SeekCommand.Execute(start);
        _vm.AddClipCommand.Execute(null);
        return _vm.SelectedClip!;
    }

    private ParamViewModel Brightness => _vm.Editor!.Params.First(p => p.Name == "brightness");

    /// <summary>A group of one solid clip with a copy at 0–2 s and one at 4–6 s; returns the copies.</summary>
    private (ClipViewModel First, ClipViewModel Second) TwoCopies()
    {
        Solid(0);
        _vm.GroupSelectionCommand.Execute(null);
        _vm.SeekCommand.Execute(4.0);
        _vm.PlaceCopyCommand.Execute(null);
        var copies = _vm.Clips.OrderBy(c => c.Start).ToList();
        Assert.Equal(new[] { 0.0, 4.0 }, copies.Select(c => c.Start));
        Assert.All(copies, c => Assert.True(c.IsGroupCopy));
        return (copies[0], copies[1]);
    }

    private void EditGroupClip(Action change)
    {
        _vm.EditGroupCommand.Execute(null);
        _vm.Select(_vm.Clips.Single());
        change();
        _vm.CloseGroupCommand.Execute(null);
    }

    [Fact]
    public void The_nearest_beat_is_the_closer_neighbour_and_the_start_counts_as_one()
    {
        double[] beats = [1, 2, 4];
        Assert.Equal(1, TimelineViewModel.NearestBeat(1.4, beats));
        Assert.Equal(2, TimelineViewModel.NearestBeat(1.6, beats));
        Assert.Equal(4, TimelineViewModel.NearestBeat(3.1, beats));
        Assert.Equal(4, TimelineViewModel.NearestBeat(9, beats));
        Assert.Equal(0, TimelineViewModel.NearestBeat(0.4, beats));
        Assert.Equal(1, TimelineViewModel.NearestBeat(0.6, beats));
        Assert.Equal(2, TimelineViewModel.NearestBeat(2, beats));
        Assert.Equal(0.7, TimelineViewModel.NearestBeat(0.7, []));
    }

    [Fact]
    public async Task With_music_clip_edges_snap_to_the_nearest_beat_until_snapping_is_switched_off()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        var beats = _vm.Analysis!.Beats;
        Assert.True(beats.Length > 5, _vm.Status);
        Assert.Equal(song, _vm.SelectedTimeline!.MusicPath);
        Assert.NotNull(_vm.SelectedTimeline.MusicHash);
        double Nearest(double t) => beats.Append(0).MinBy(b => Math.Abs(b - t));

        var clip = Solid(3.1);
        Assert.Equal(Nearest(3.1), clip.Start);
        Assert.Equal(Nearest(clip.Start + 2), clip.End, 6);

        _vm.MoveClip(clip, 5.2, 0);
        Assert.Equal(Nearest(5.2), clip.Clip.Start);
        _vm.ResizeClip(clip, left: false, 7.9);
        Assert.Equal(Nearest(7.9), clip.Clip.Start + clip.Clip.Duration, 6);
        _vm.ResizeClip(clip, left: true, 4.1);
        Assert.Equal(Nearest(4.1), clip.Clip.Start);
        Assert.Equal(Nearest(7.9), clip.Clip.Start + clip.Clip.Duration, 6); // the end stayed

        _vm.SnapToBeats = false;
        _vm.MoveClip(clip, 5.2, 0);
        Assert.Equal(5.2, clip.Clip.Start);

        // A group has no music of its own: nothing snaps in there.
        _vm.SnapToBeats = true;
        _vm.Select(clip);
        _vm.GroupSelectionCommand.Execute(null);
        _vm.EditGroupCommand.Execute(null);
        Assert.Null(_vm.Music);
        _vm.ResizeClip(_vm.Clips.Single(), left: false, 1.07);
        _vm.MoveClip(_vm.Clips.Single(), 0.13, 0);
        Assert.Equal(0.13, _vm.Clips.Single().Clip.Start);
        Assert.Equal(1.07, _vm.Clips.Single().Clip.Duration, 6);
    }

    [Fact]
    public async Task With_music_the_playhead_and_the_lights_follow_the_player_and_stop_at_its_end()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        _vm.SnapToBeats = false;
        Solid(4);
        _vm.SeekCommand.Execute(0.0);

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.True(_player.IsPlaying);
        Assert.Equal(0, await Step());

        _player.PositionSeconds = 5;
        _vm.Tick();
        Assert.Equal(5, _vm.Position);
        Assert.Equal(1, await Step(), 3);

        _vm.SeekCommand.Execute(1.0); // scrubbing moves the music
        Assert.Equal(1, _player.PositionSeconds);

        _player.IsPlaying = false; // played to the end
        _vm.Tick();
        await Until(() => !_vm.IsOutputOn && _device.IsOff, "the lights to go off");
        Assert.False(_vm.IsPlaying);
    }

    [Fact]
    public async Task Moving_or_resizing_a_clip_shows_in_the_next_frame()
    {
        var clip = Solid(0);
        Assert.Equal((0.0, 2.0), (clip.Clip.Start, clip.Clip.Duration));
        Assert.Empty(_device.SentFrames);

        await Start();
        Assert.Equal(1, await At(1), 3);
        Assert.Equal(0, await At(6));

        _vm.MoveClip(clip, 5, 0);
        Assert.Equal(5, clip.Start);
        Assert.Equal(0, await At(1));
        Assert.Equal(1, await At(6), 3);

        _vm.ResizeClip(clip, left: false, 5.5);
        Assert.Equal(0.5, clip.Duration);
        Assert.Equal(0, await At(6));

        clip.Duration = 3; // the number boxes
        clip.FadeIn = 2;
        Assert.Equal(0.5, await At(6), 3);

        // Onto a second track, and beyond the end: the timeline grows.
        _vm.AddTrackCommand.Execute(null);
        _vm.MoveClip(clip, 40, 1);
        Assert.Equal(1, clip.TrackIndex);
        Assert.Same(clip.Clip, _vm.Current!.Tracks[1].Clips.Single());
        Assert.Empty(_vm.Current.Tracks[0].Clips);
        Assert.Equal(43, _vm.Length);

        // A keyframed parameter is edited as a list on the clip.
        _vm.Select(clip);
        Brightness.Kind = ParamKind.Keyframes;
        Brightness.Keys[0].Value = 0.25;
        clip.FadeIn = 0;
        Assert.Equal(0.25, await At(41), 3);
    }

    [Fact]
    public async Task Without_music_playback_runs_on_its_own_clock_and_the_lights_go_off_at_the_end()
    {
        Solid(0);
        _vm.Length = 3;
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);

        Assert.Equal(1, await Step(), 3);
        _vm.Tick();
        Assert.Equal(0.25, _vm.Position);

        await _vm.PlayPauseCommand.ExecuteAsync(null); // pause: the frame is held, time stands
        await Step();
        _vm.Tick();
        Assert.Equal(0.25, _vm.Position);
        Assert.True(_vm.IsOutputOn);

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _time.Advance(TimeSpan.FromSeconds(3));
        _vm.Tick();
        await Until(() => !_vm.IsOutputOn && _device.IsOff, "the lights to go off");
        Assert.False(_vm.IsPlaying);
        Assert.Equal(3, _vm.Position);
    }

    [Fact]
    public void A_modifier_applies_to_the_tracks_that_are_ticked()
    {
        var below = Solid(0);
        _vm.AddTrackCommand.Execute(null);
        _vm.SelectedEffect = Info("trail");
        _vm.SeekCommand.Execute(0.0);
        _vm.AddClipCommand.Execute(null);
        var trail = _vm.SelectedClip!.Clip;
        _vm.AddTrackCommand.Execute(null);
        _vm.Select(below);
        Assert.False(_vm.IsModifierSelected);
        Select(trail);
        Assert.True(_vm.IsModifierSelected && _vm.AllTracks);
        Assert.Empty(_vm.TargetTracks);

        // It starts with what it changed so far: the tracks below it.
        _vm.AllTracks = false;
        Assert.Equal([("Track 1", true), ("Track 3", false)], _vm.TargetTracks.Select(t => (t.Track.Name, t.IsOn)));
        Assert.Equal([_vm.Tracks[0].Track.Id], trail.AppliesTo);
        _vm.TargetTracks[1].IsOn = true;
        _vm.TargetTracks[0].IsOn = false;
        Assert.Equal([_vm.Tracks[2].Track.Id], trail.AppliesTo);
        _vm.UndoCommand.Execute(null);
        Select(_vm.Tracks[1].Track.Clips[0]);
        Assert.Equal([true, true], _vm.TargetTracks.Select(t => t.IsOn));

        // What it changes goes into a group: it changes the group.
        _vm.Select(_vm.Clips.First(c => c.TrackIndex == 0));
        _vm.GroupSelectionCommand.Execute(null);
        Assert.Contains(_vm.Tracks[^1].Track.Id, _vm.Tracks[1].Track.Clips[0].AppliesTo!);

        Select(_vm.Tracks[1].Track.Clips[0]);
        _vm.AllTracks = true;
        Assert.Null(_vm.Tracks[1].Track.Clips[0].AppliesTo);
        Assert.Empty(_vm.TargetTracks);

        void Select(Clip clip) => _vm.Select(_vm.Clips.First(c => c.Clip == clip));
    }

    [Fact]
    public async Task Keys_stretch_with_the_clip()
    {
        var clip = Solid(0); // 2 s
        Assert.Equal("%", Keys(1).KeyUnit);
        clip.Duration = 8;
        Assert.Equal([0.0, 50], Brightness.Keys.Select(k => k.Time));
        await Start();
        Assert.Equal(0.5, await At(2), 3);
        Assert.Equal(1, await At(4), 3);

        // Keys from a show made before they did: they stay where they are, and stretch from the first change of the length.
        clip.Duration = 2;
        clip.Clip.Content.Params["brightness"] = new KeyframeParam([new Keyframe(0, 0f), new Keyframe(1, 1f)]);
        _vm.Select(null);
        _vm.Select(clip);
        Assert.Equal([0.0, 50], Brightness.Keys.Select(k => k.Time));
        clip.Duration = 4;
        Assert.Equal([0.0, 50], Brightness.Keys.Select(k => k.Time));
        Assert.Equal(0.5, await At(1), 3);
        Assert.Equal(1, await At(2), 3);
        clip.Duration = 2;

        // "Add key": at the end, then between the last two.
        Brightness.AddKeyCommand.Execute(null);
        Brightness.AddKeyCommand.Execute(null);
        Assert.Equal([0.0, 50, 75, 100], Brightness.Keys.Select(k => k.Time));
        Assert.Equal([true, true, true, false], Brightness.Keys.Select(k => k.HasNext));

        // A preset takes them along.
        _vm.Library.PresetName = "rise";
        _vm.Library.SavePresetCommand.Execute(null);
        _vm.SeekCommand.Execute(10.0);
        _vm.AddClipCommand.Execute(null);
        _vm.SelectedClip!.Duration = 4;
        Assert.Equal(0.5, await At(11), 3);
        Assert.Equal(1, await At(12), 3);

        // The copies of a group stretch as a whole.
        Solid(20);
        _vm.GroupSelectionCommand.Execute(null);
        Assert.Equal(GroupTimeMode.Stretch, _vm.CopyTimeMode);
        _vm.OpenGroup(_vm.SelectedClip!);
        Assert.True(_vm.IsEditingGroup);
        _vm.Select(_vm.Clips.Single());
        Assert.Equal([0.0, 50], Keys(1).Keys.Select(k => k.Time));
        _vm.CloseGroupCommand.Execute(null);
        _vm.Select(_vm.Clips.Single(c => c.IsGroupCopy));
        _vm.SelectedClip!.Duration = 4;
        Assert.Equal(0.5, await At(21), 3);
        Assert.Equal(1, await At(22), 3);

        // The brightness rises from 0 to 1 until that second.
        ParamViewModel Keys(double until)
        {
            Brightness.Value = 0;
            Brightness.Kind = ParamKind.Keyframes;
            Brightness.AddKeyCommand.Execute(null);
            var key = Brightness.Keys[1];
            (key.Time, key.Value) = (until / Brightness.Span * 100, 1);
            return Brightness;
        }
    }

    [Fact]
    public async Task Editing_a_group_changes_every_copy()
    {
        TwoCopies();
        var group = Assert.Single(_vm.Groups);
        Assert.Equal("Group 1", group.Name);
        Assert.Equal(2, group.Definition.Length);

        await Start();
        Assert.Equal(1, await At(1), 3);
        Assert.Equal(0, await At(3));
        Assert.Equal(1, await At(5), 3);

        _vm.EditGroupCommand.Execute(null);
        Assert.True(_vm.IsEditingGroup);
        Assert.Same(group.Definition.Content, _vm.Current);
        _vm.Select(_vm.Clips.Single());
        Brightness.Value = 0.5;
        Assert.Equal(0.5, await At(1), 3); // the group itself plays while it is edited
        _vm.CloseGroupCommand.Execute(null);

        Assert.Equal(0.5, await At(1), 3);
        Assert.Equal(0.5, await At(5), 3);

        // A group cannot be placed into itself.
        _vm.EditGroupCommand.Execute(null);
        _vm.PlaceCopyCommand.Execute(null);
        Assert.Single(_vm.Clips);
        Assert.Contains("itself", _vm.Status);
    }

    [Fact]
    public async Task An_override_changes_only_its_copy_and_goes_when_the_parameter_is_no_longer_exposed()
    {
        var (_, second) = TwoCopies();
        _vm.Select(second);
        Assert.True(_vm.IsCopySelected);
        Assert.Empty(_vm.Overrides); // nothing exposed yet

        EditGroupClip(() =>
        {
            Assert.Equal(new[] { "brightness" }, _vm.ExposableParams);
            _vm.ExposeCommand.Execute(null);
            _vm.ExposeCommand.Execute(null); // once is enough
            Assert.Single(_vm.Exposed);
        });

        await Start();
        second = _vm.Clips.First(c => c.Start == 4);
        _vm.Select(second);
        var own = Assert.Single(_vm.Overrides);
        Assert.False(own.IsOverridden);
        Assert.Null(own.Param);

        own.IsOverridden = true;
        Assert.Equal(1, own.Param!.Value); // starts with the group's value
        own.Param.Value = 0.25;
        Assert.Equal(1, await At(1), 3);
        Assert.Equal(0.25, await At(5), 3);

        // The group changes: the copy with its own value keeps it.
        EditGroupClip(() => Brightness.Value = 0.5);
        Assert.Equal(0.5, await At(1), 3);
        Assert.Equal(0.25, await At(5), 3);

        // Crop: a copy longer than its group goes dark after the group's length; Loop starts over.
        second = _vm.Clips.First(c => c.Start == 4);
        _vm.Select(second);
        second.Duration = 4;
        Assert.Equal(0.25, await At(7), 3);
        _vm.CopyTimeMode = GroupTimeMode.Crop;
        Assert.Equal(0, await At(7));

        var copy = (GroupInstanceEffect)second.Clip.Content;
        EditGroupClip(() => _vm.UnexposeCommand.Execute(_vm.Exposed.Single()));
        Assert.Empty(copy.Overrides);
        Assert.Equal(0.5, await At(5), 3);
        Assert.Null(_vm.Notice);
    }

    [Fact]
    public void Values_for_parameters_a_group_does_not_expose_are_reported_and_can_be_removed()
    {
        var (first, _) = TwoCopies();
        var copy = (GroupInstanceEffect)first.Clip.Content;
        copy.Overrides["sparkle"] = new ConstantParam(1); // as a show edited by hand, or by an older release
        _vm.ShowName = "stale";
        _doc.Save();
        _doc.Open("stale");

        Assert.Contains("'sparkle'", _vm.Notice);
        Assert.Equal(2, _vm.Clips.Count);
        _vm.Select(_vm.Clips.First(c => c.Start == 4));
        Assert.Null(_vm.UnknownOverrides);
        _vm.Select(_vm.Clips.First(c => c.Start == 0));
        Assert.Contains("'sparkle'", _vm.UnknownOverrides);

        _vm.RemoveUnknownOverridesCommand.Execute(null);
        Assert.Null(_vm.UnknownOverrides);
        Assert.Null(_vm.Notice);
        Assert.Empty(((GroupInstanceEffect)_vm.SelectedClip!.Clip.Content).Overrides);
    }

    [Fact]
    public async Task Make_independent_gives_the_copy_its_own_group_named_copy()
    {
        var (_, second) = TwoCopies();
        _vm.Select(second);
        _vm.MakeIndependentCommand.Execute(null);

        Assert.Equal(new[] { "Group 1", "Group 1 copy" }, _vm.Groups.Select(g => g.Name));
        Assert.Equal("Group 1 copy", _vm.SelectedGroup!.Name);
        Assert.Equal("Group 1 copy", _vm.CopyGroupName);
        Assert.Equal("Group: Group 1 copy", _vm.SelectedClip!.Title);

        await Start();
        _vm.SelectedGroup = _vm.Groups[0];
        EditGroupClip(() => Brightness.Value = 0.5);
        Assert.Equal(0.5, await At(1), 3);
        Assert.Equal(1, await At(5), 3); // no longer follows
    }

    [Fact]
    public void Grouping_clips_of_two_tracks_keeps_their_timing_and_blending_inside_the_group()
    {
        var a = Solid(1);
        _vm.AddTrackCommand.Execute(null);
        var b = Solid(2);
        _vm.SelectedTrack!.Name = "Glow";
        _vm.Editor!.Blend = BlendMode.Add;
        _vm.Editor.Priority = 3;
        Assert.Equal((BlendMode.Add, 3), (_vm.Current!.Tracks[1].Blend, _vm.Current.Tracks[1].Priority));

        _vm.Select(a);
        _vm.Select(b, add: true);
        _vm.GroupSelectionCommand.Execute(null);

        var group = _vm.Groups.Single().Definition;
        Assert.Equal(3, group.Length);
        Assert.Equal(new[] { 0.0, 1.0 }, group.Content.Tracks.Select(t => t.Clips.Single().Start));
        Assert.Equal(("Glow", BlendMode.Add, 3), (group.Content.Tracks[1].Name, group.Content.Tracks[1].Blend, group.Content.Tracks[1].Priority));
        var copy = Assert.Single(_vm.Clips);
        Assert.Equal((1.0, 3.0, 2), (copy.Start, copy.Duration, copy.TrackIndex));
        Assert.Equal(3, _vm.Current.Tracks[2].Priority); // on top of where the clips were

        _vm.RemoveClipsCommand.Execute(null);
        Assert.Empty(_vm.Clips);
        _vm.GroupSelectionCommand.Execute(null); // nothing selected
        Assert.Single(_vm.Groups);
    }

    [Fact]
    public async Task Music_on_a_network_path_is_refused_without_touching_it()
    {
        const string remote = @"\\192.0.2.1\share\song.mp3"; // a test address nothing answers on: touching it would hang for seconds
        var show = new Show { Timelines = [new Timeline { Name = "T", Length = 5, MusicPath = remote, Tracks = [new Track()] }] };
        _ws.SaveShow("remote", show);
        var sw = Stopwatch.StartNew();
        _doc.Open("remote");
        await Until(() => _vm.Status.Contains("another computer"), "the refusal");
        Assert.Null(_vm.Analysis);

        _vm.SelectedTimeline!.MusicPath = null;
        await _vm.LoadMusicAsync(remote);
        Assert.Contains("another computer", _vm.Status);
        Assert.Null(_vm.SelectedTimeline.MusicPath);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed.TotalSeconds:0.0} s: the path was touched");

        Solid(0); // and the timeline still plays, on its own clock
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
    }

    [Fact]
    public void A_clip_stays_inside_its_group_and_numbers_out_of_range_show_as_they_were_stored()
    {
        var clip = Solid(0);
        clip.Start = -3; // typed into the box
        Assert.Equal((0.0, 0.0), (clip.Start, clip.Clip.Start));
        clip.Duration = 0;
        Assert.Equal((TimelineViewModel.MinClipSeconds, TimelineViewModel.MinClipSeconds), (clip.Duration, clip.Clip.Duration));
        clip.Duration = 2;

        _vm.GroupSelectionCommand.Execute(null);
        _vm.EditGroupCommand.Execute(null);
        var inner = _vm.Clips.Single();
        _vm.ResizeClip(inner, left: false, 1);

        _vm.MoveClip(inner, 5, 0); // dragged past the end: moved back in, as long as it was
        Assert.Equal((1.0, 1.0), (inner.Start, inner.Duration));
        Assert.Equal((1.0, 1.0), (inner.Clip.Start, inner.Clip.Duration));
        Assert.Equal(2, _vm.Length);
        Assert.Equal(2, _vm.EditingGroup!.Length);
        Assert.Contains("kept inside the group", _vm.Status);

        _vm.ResizeClip(inner, left: false, 9); // the end dragged past the end: stops there
        Assert.Equal((1.0, 1.0), (inner.Start, inner.Duration));
        inner.Start = 0.5;
        inner.Duration = 7;
        Assert.Equal((0.5, 1.5), (inner.Clip.Start, inner.Clip.Duration));

        _vm.Length = 4; // the group's length is set on purpose
        Assert.Equal(4, _vm.EditingGroup.Length);
        inner.Duration = 3;
        Assert.Equal(3, inner.Clip.Duration);

        _vm.SeekCommand.Execute(3.5);
        _vm.AddClipCommand.Execute(null); // two seconds do not fit at 3.5: it goes where they do
        Assert.Equal((2.0, 2.0), (_vm.SelectedClip!.Clip.Start, _vm.SelectedClip.Clip.Duration));
        Assert.Equal(4, _vm.Length);
    }

    [Fact]
    public void Selected_clips_move_together_and_stop_together()
    {
        _vm.AddTrackCommand.Execute(null);
        _vm.AddTrackCommand.Execute(null);
        _vm.SelectTrack(0);
        var first = Solid(1); // 1 to 3 s
        _vm.SelectTrack(1);
        var second = Solid(4); // 4 to 6 s
        _vm.SelectTrack(1);
        var other = Solid(8);
        _vm.Select(first);
        _vm.Select(second, add: true);
        (double, int, double, int) Places() => (first.Clip.Start, first.TrackIndex, second.Clip.Start, second.TrackIndex);

        _vm.MoveClip(second, 5, 2);
        Assert.Equal((2.0, 1, 5.0, 2), Places());
        Assert.Contains(first.Clip, _vm.Current!.Tracks[1].Clips);
        Assert.Contains(second.Clip, _vm.Current.Tracks[2].Clips);
        _vm.MoveClip(second, 5, 9); // the lower one is on the last track: neither goes on
        Assert.Equal((2.0, 1, 5.0, 2), Places());
        _vm.MoveClip(second, 0.5, 2); // the first one is at the start before the dragged one is
        Assert.Equal((0.0, 1, 3.0, 2), Places());
        _vm.MoveClip(second, 4, 0); // only one track up is possible
        Assert.Equal((1.0, 0, 4.0, 1), Places());
        Assert.Equal((8.0, 1), (other.Clip.Start, other.TrackIndex)); // not selected
        _vm.EndDrag();
        _vm.UndoCommand.Execute(null); // the whole drag, of both
        Assert.Equal([1.0, 4.0, 8.0], _vm.Clips.Select(c => c.Start));
        Assert.Equal([0, 1, 1], _vm.Clips.Select(c => c.TrackIndex));

        // A clip that is not selected moves alone; a timeline grows at its end.
        _vm.Select(_vm.Clips[0]);
        _vm.MoveClip(_vm.Clips[2], _vm.Length, 1);
        Assert.Equal((1.0, _vm.Length - 2), (_vm.Clips[0].Start, _vm.Clips[2].Start));

        // In a group the end is an end.
        _vm.Select(_vm.Clips[0]);
        _vm.Select(_vm.Clips[1], add: true);
        _vm.GroupSelectionCommand.Execute(null);
        _vm.EditGroupCommand.Execute(null); // 5 s: 0 to 2 and 3 to 5
        _vm.Length = 6;
        _vm.Select(_vm.Clips[0]);
        _vm.Select(_vm.Clips[1], add: true);
        _vm.MoveClip(_vm.Clips[0], 4, 0);
        Assert.Equal([1.0, 4.0], _vm.Clips.Select(c => c.Clip.Start));
        Assert.Equal(6, _vm.Length);
        Assert.Contains("clips were kept inside the group", _vm.Status);
    }

    [Fact]
    public async Task Arrow_steps_move_the_selected_clips_by_frames_beats_and_tracks()
    {
        Assert.False(_vm.NudgeClips(1, false, 0)); // nothing selected
        _vm.AddTrackCommand.Execute(null);
        _vm.SelectTrack(0);
        var first = Solid(1);
        _vm.SelectTrack(0);
        var second = Solid(4);
        _vm.Select(first, add: true); // shown in the side panel
        Assert.Same(first, _vm.SelectedClip);

        Assert.True(_vm.NudgeClips(1, false, 0));
        _vm.NudgeClips(1, false, 1);
        Assert.Equal((1 + 2 * _vm.FrameSeconds, 4 + 2 * _vm.FrameSeconds), (first.Clip.Start, second.Clip.Start), new Close());
        Assert.Equal((1, 1), (first.TrackIndex, second.TrackIndex));
        _vm.NudgeClips(-1, true, 0); // no beats: 1 s
        _vm.NudgeClips(-1, true, 0);
        Assert.Equal((0.0, 3.0), (first.Clip.Start, second.Clip.Start), new Close());
        _vm.UndoCommand.Execute(null); // quick presses are one step
        Assert.Equal([1.0, 4.0], _vm.Clips.Select(c => c.Start));

        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        var beats = _vm.Music!.Beats;
        _vm.Select(_vm.Clips[0]);
        _vm.NudgeClips(1, true, 0);
        Assert.Equal(beats.First(b => b > 1 + 1e-6), _vm.Clips[0].Clip.Start);
        _vm.NudgeClips(1, false, 0); // a frame off the beat: it does not snap back
        Assert.Equal(beats.First(b => b > 1 + 1e-6) + _vm.FrameSeconds, _vm.Clips[0].Clip.Start, 9);
    }

    private sealed class Close : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) a, (double, double) b) => Math.Abs(a.Item1 - b.Item1) < 1e-9 && Math.Abs(a.Item2 - b.Item2) < 1e-9;
        public int GetHashCode((double, double) x) => 0;
    }

    [Fact]
    public void Undo_and_redo_step_through_clip_track_and_group_operations()
    {
        Assert.False(_vm.CanUndo);
        var clip = Solid(0);                         // 1
        _vm.MoveClip(clip, 1, 0);                    // 2: one drag ...
        _vm.MoveClip(clip, 2, 0);
        _vm.MoveClip(clip, 3, 0);
        _vm.EndDrag();
        _vm.MoveClip(clip, 4, 0);                    // 3: ... and the next
        _vm.EndDrag();
        _vm.Select(clip);
        _vm.Editor!.Params.First(p => p.Name == "brightness").Value = 0.5; // 4: a slider ...
        _vm.Editor.Params.First(p => p.Name == "brightness").Value = 0.25; //    ... is one step
        _vm.GroupSelectionCommand.Execute(null);     // 5
        _vm.AddTrackCommand.Execute(null);           // 6
        Assert.Equal(3, _vm.Tracks.Count);
        Assert.Single(_vm.Groups);

        double Start() => _vm.Clips.Single().Clip.Start;
        float Brightness() => ((ConstantParam)_vm.Clips.Single().Clip.Content.Params["brightness"]).Value;

        _vm.UndoCommand.Execute(null);               // the track
        Assert.Equal(2, _vm.Tracks.Count);
        Assert.True(_vm.CanRedo);
        _vm.UndoCommand.Execute(null);               // the group
        Assert.Empty(_vm.Groups);
        Assert.False(_vm.Clips.Single().IsGroupCopy);
        Assert.Equal((4.0, 0.25f), (Start(), Brightness()));
        _vm.UndoCommand.Execute(null);               // the slider
        Assert.Equal(1f, Brightness());
        _vm.UndoCommand.Execute(null);               // the second drag
        Assert.Equal(3, Start());
        _vm.UndoCommand.Execute(null);               // the first drag
        Assert.Equal(0, Start());
        _vm.UndoCommand.Execute(null);               // the clip
        Assert.Empty(_vm.Clips);
        Assert.False(_vm.CanUndo);
        _vm.UndoCommand.Execute(null);               // nothing left: nothing happens
        Assert.Empty(_vm.Clips);

        for (int i = 0; i < 5; i++) _vm.RedoCommand.Execute(null);
        Assert.Single(_vm.Groups);
        Assert.True(_vm.Clips.Single().IsGroupCopy);
        Assert.Equal(4, _vm.Clips.Single().Clip.Start);
        Assert.Equal(2, _vm.Tracks.Count);
        Assert.True(_vm.CanRedo);

        _vm.AddTrackCommand.Execute(null);           // a new change: what was undone is gone
        Assert.False(_vm.CanRedo);

        for (int i = 0; i < 60; i++) _vm.AddTrackCommand.Execute(null);
        int undone = 0;
        for (; _vm.CanUndo; undone++) _vm.UndoCommand.Execute(null);
        Assert.Equal(50, undone);
    }

    [Fact]
    public async Task Undo_while_playing_shows_in_the_next_frame_and_keeps_the_playhead()
    {
        var clip = Solid(0);
        await Start();
        Assert.Equal(1, await At(1), 3);
        _vm.MoveClip(clip, 5, 0);
        Assert.Equal(0, await Step());

        _vm.UndoCommand.Execute(null);
        Assert.Equal(1, _vm.Position);
        Assert.Equal(1, await Step(), 3);
        _vm.RedoCommand.Execute(null);
        Assert.Equal(0, await Step());
    }

    [Fact]
    public async Task Play_right_after_stop_waits_for_the_lights_to_be_off_and_the_3D_only_engine_is_replaced()
    {
        Solid(0);
        foreach (bool lights in new[] { true, false, false })
        {
            _vm.OnLights = lights;
            await _vm.PlayPauseCommand.ExecuteAsync(null);
            Assert.True(_vm.IsPlaying, _vm.Status);
            Assert.Equal(1, await Step(), 3);
            Assert.Equal(lights, _engine.IsRunning);
            var stop = _vm.StopCommand.ExecuteAsync(null); // not awaited: Play comes while it is still stopping
            await _vm.PlayPauseCommand.ExecuteAsync(null);
            Assert.True(stop.IsCompleted);
            Assert.True(_vm.IsOutputOn && _vm.IsPlaying, _vm.Status);
            Assert.Equal(1, await Step(), 3);
            await _vm.StopCommand.ExecuteAsync(null);
            Assert.False(_engine.IsRunning);
        }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task The_scene_and_timeline_parts_edit_one_show_without_saving_in_between()
    {
        var shell = TestShell.Create(_ws, _settings);
        var show = shell.Pages.OfType<ShowViewModel>().Single();
        var (effects, timeline) = (show.Effects, show.Timeline);

        // A scene made while a scene is edited ...
        shell.NavigateCommand.Execute("Show");
        effects.AddSceneCommand.Execute(null);
        show.EditedScene = effects.SelectedScene;
        effects.SelectedScene!.Name = "Glow";
        effects.SelectedEffect = effects.Effects.First(e => e.TypeName == "solid");
        effects.AddLayerCommand.Execute(null);
        effects.SelectedLayer!.Blend = BlendMode.Add;
        effects.AddLayerCommand.Execute(null);
        effects.ShowName = "Shared";

        // ... is there on the timeline, to be placed and grouped.
        await show.EnterTimelineCommand.ExecuteAsync(null);
        Assert.Equal("Shared", timeline.ShowName);
        timeline.SelectedScene = timeline.Scenes.Single(s => s.Name == "Glow");
        timeline.PlaceSceneCommand.Execute(null);
        Assert.Equal(2, timeline.Clips.Count);
        Assert.All(timeline.Clips, c => Assert.True(c.IsSelected));
        Assert.Equal(new[] { 0.0, 4.0 }, new[] { timeline.Clips[0].Start, timeline.Clips[0].Duration });
        Assert.Equal(BlendMode.Add, timeline.Tracks[timeline.Clips[0].TrackIndex].Track.Blend);
        Assert.NotSame(effects.SelectedLayer.Layer.Content, timeline.Clips[1].Clip.Content); // a copy
        timeline.GroupSelectionCommand.Execute(null);

        // The group made there is there for the scene, and the scene is still selected.
        show.EditedScene = effects.SelectedScene;
        Assert.Equal("Group 1", Assert.Single(effects.Groups).Name);
        Assert.Equal("Glow", effects.SelectedScene.Name);
        Assert.Null(effects.Notice);

        // The parts share one undo history: the timeline takes back what was renamed in the scene too.
        effects.SelectedScene.Name = "Glow 2";
        await show.EnterTimelineCommand.ExecuteAsync(null);
        Assert.Contains(timeline.Scenes, s => s.Name == "Glow 2");
        show.UndoCommand.Execute(null); // the name
        Assert.Contains(timeline.Scenes, s => s.Name == "Glow");
        Assert.Contains(effects.Scenes, s => s.Name == "Glow"); // and the scene list shows what came back
        Assert.True(Assert.Single(timeline.Clips).IsGroupCopy);
        show.UndoCommand.Execute(null); // the group
        Assert.Equal(2, timeline.Clips.Count);
        show.UndoCommand.Execute(null); // the scene placed
        Assert.Empty(timeline.Clips);

        // Saved, a new show is new for both parts, and the saved one comes back for both.
        show.RedoCommand.Execute(null);
        effects.SaveShowCommand.Execute(null);
        Assert.Contains("Shared", _ws.ShowNames());
        await effects.NewShowCommand.ExecuteAsync(null);
        Assert.Empty(timeline.Clips);
        Assert.Equal("Show 1", effects.ShowName);
        Assert.Equal("Scene 1", Assert.Single(effects.Scenes).Name);
        effects.SelectedShowName = "Shared";
        await effects.LoadShowCommand.ExecuteAsync(null);
        Assert.Equal(2, effects.Scenes.Count);
        Assert.Equal("Shared", timeline.ShowName);
        Assert.Equal(2, timeline.Clips.Count);
        Assert.False(show.CanUndo); // another show: its history is not this one's
        await shell.ShutdownAsync();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_screen_renders_and_a_clip_is_dragged_and_resized_in_the_lanes()
    {
        var shell = TestShell.Create(_ws, _settings);
        var vm = shell.ShowPage!.Timeline;
        var window = new Avalonia.Controls.Window { Width = 1400, Height = 800, Content = new Views.MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        vm.SelectedEffect = vm.Effects.First(e => e.TypeName == "solid");
        vm.AddClipCommand.Execute(null); // 0–2 s; 60 pixels a second
        vm.GroupSelectionCommand.Execute(null);
        var clip = vm.SelectedClip!;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // the lanes draw
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var lanes = window.GetVisualDescendants().OfType<TimelineLanes>().Single();
        Point In(double x, double y) => lanes.TranslatePoint(new Point(x, y), window)!.Value;
        double row = 56 + clip.TrackIndex * 40 + 10;

        // The body: one second to the right.
        window.MouseDown(In(60, row), MouseButton.Left);
        window.MouseMove(In(120, row));
        window.MouseUp(In(120, row), MouseButton.Left);
        Assert.Equal(1, clip.Clip.Start, 3);
        Assert.Equal(2, clip.Clip.Duration, 3);

        // The right edge (at 3 s): half a second longer.
        window.MouseDown(In(178, row), MouseButton.Left);
        window.MouseMove(In(210, row));
        window.MouseUp(In(210, row), MouseButton.Left);
        Assert.Equal(1, clip.Clip.Start, 3);
        Assert.Equal(2.5, clip.Clip.Duration, 3);

        // Ctrl+Z and Ctrl+Y, with the focus in the lanes after the click.
        window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
        Assert.Equal(2, vm.Clips.Single().Clip.Duration, 3);
        window.KeyPressQwerty(PhysicalKey.Y, RawInputModifiers.Control);
        clip = vm.Clips.Single();
        Assert.Equal(2.5, clip.Clip.Duration, 3);

        // The top band moves the playhead; an empty row selects its track.
        window.MouseDown(In(300, 10), MouseButton.Left);
        window.MouseUp(In(300, 10), MouseButton.Left);
        Assert.Equal(5, vm.Position, 3);
        window.MouseDown(In(500, 56 + 10), MouseButton.Left);
        window.MouseUp(In(500, 56 + 10), MouseButton.Left);
        Assert.Null(vm.SelectedClip);
        Assert.Same(vm.Tracks[0], vm.SelectedTrack);

        vm.EditGroupCommand.Execute(null);
        vm.Select(vm.Clips.Single());
        vm.ExposeCommand.Execute(null);
        vm.CloseGroupCommand.Execute(null);
        vm.Select(vm.Clips[0]);
        vm.Overrides.Single().IsOverridden = true;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // the lanes draw
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        window.Close();
    }

    [Fact]
    public void An_effect_dropped_on_the_lanes_becomes_a_clip_there_and_is_one_undo_step()
    {
        _vm.AddTrackCommand.Execute(null);
        var sparkle = _vm.Effects.First(e => e.TypeName == "sparkle");
        _vm.DropEffect(sparkle, 3.25, 1);

        var clip = _vm.Clips.Single();
        Assert.Equal((3.25, TimelineViewModel.DroppedClipSeconds, 1), (clip.Clip.Start, clip.Clip.Duration, clip.TrackIndex));
        Assert.IsType<Sparkle>(clip.Clip.Content);
        Assert.Same(clip.Clip, _vm.Current!.Tracks[1].Clips.Single());
        Assert.Same(clip, _vm.SelectedClip);

        _vm.DropEffect(sparkle, 28, 99); // beyond the last track and the end: the last track, and the timeline grows
        Assert.Equal(2, _vm.Current.Tracks[1].Clips.Count);
        Assert.Equal(32, _vm.Length);

        _vm.UndoCommand.Execute(null);
        Assert.Same(_vm.Clips.Single().Clip, _vm.Current!.Tracks[1].Clips.Single());
        _vm.UndoCommand.Execute(null);
        Assert.Empty(_vm.Clips);
        Assert.True(_vm.CanUndo); // the track that was added before is still there to take back
        Assert.Equal(2, _vm.Tracks.Count);
    }

    [Fact]
    public void A_clip_saved_as_preset_is_dropped_again_with_its_settings()
    {
        var chase = _vm.Effects.First(e => e.TypeName == "chase");
        _vm.DropEffect(chase, 0, 0);
        var first = (Chase)_vm.SelectedClip!.Clip.Content;
        first.PaletteName = "Fire";
        first.Params["speed"] = new ConstantParam(33);

        _vm.Library.PresetName = "Hot chase";
        _vm.Library.SavePresetCommand.Execute(null);
        var preset = _ws.Presets.All.Single();
        Assert.Same(preset, _vm.SelectedEffect);
        _vm.DropEffect(preset, 10, 0);

        var copy = Assert.IsType<Chase>(_vm.SelectedClip!.Clip.Content);
        Assert.NotSame(first, copy);
        Assert.Equal(("Fire", new ConstantParam(33)), (copy.PaletteName, (ConstantParam)copy.Params["speed"]));
    }

    [Fact]
    public async Task A_dropped_clip_snaps_to_the_beat_and_the_effect_list_filters_picks_and_adds()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        Assert.NotNull(_vm.Music);
        _vm.DropEffect(_vm.Effects.First(e => e.TypeName == "solid"), 1.3, 0);
        double start = _vm.Clips.Single().Clip.Start;
        Assert.Equal(TimelineViewModel.NearestBeat(1.3, _vm.Music!.Beats), start);
        Assert.Equal(_vm.Snap(start + 4) - start, _vm.Clips.Single().Clip.Duration, 6);

        var library = _vm.Library;
        Assert.Equal(_vm.Effects.Count, library.Items.Count);
        Assert.Equal(_vm.Effects.Select(e => e.Family).Distinct(), library.Items.Select(i => i.FamilyHeader).OfType<string>());
        Assert.Equal("chase", library.Selected!.Info.TypeName); // what the screen starts with

        library.Search = "  FLAKES ";
        Assert.Equal("snowfall", library.Items.Single().Info.TypeName);
        Assert.Equal("Classic", library.Items[0].FamilyHeader);
        Assert.Null(library.Selected);
        Assert.Equal("chase", _vm.SelectedEffect.TypeName); // hidden by the search, still what Add clip adds

        library.Selected = library.Items[0];
        Assert.Equal("snowfall", _vm.SelectedEffect.TypeName);
        library.Search = "";
        Assert.Equal("snowfall", library.Selected!.Info.TypeName);

        _vm.SnapToBeats = false;
        _vm.SeekCommand.Execute(6.0);
        library.Activate(library.Items.First(i => i.Info.TypeName == "fire")); // a double click
        Assert.Equal("fire", _vm.SelectedEffect.TypeName);
        Assert.IsType<Fire>(_vm.SelectedClip!.Clip.Content);
        Assert.Equal(6, _vm.SelectedClip.Clip.Start);
    }

    [Fact]
    public async Task The_loop_selection_is_set_and_cleared_and_playback_starts_over_at_its_start()
    {
        Assert.Null(_vm.LoopRange);
        _vm.SetLoopRange(2.5, 0.5); // drawn right to left
        Assert.Equal((0.5, 2.5), _vm.LoopRange);
        Assert.True(_vm.HasLoopRange);
        _vm.SetLoopRange(2, 2.01); // too short to play
        Assert.Null(_vm.LoopRange);
        _vm.SetLoopRange(-5, 500); // kept inside the timeline
        Assert.Equal((0.0, 30.0), _vm.LoopRange);
        _vm.ClearLoopRangeCommand.Execute(null);
        Assert.Null(_vm.LoopRange);
        Assert.False(_vm.CanUndo); // the selection is no edit of the show

        Solid(1); // lit from 1 to 3 s

        _vm.SetLoopRange(0.5, 1.5);
        _vm.SeekCommand.Execute(10.0);
        await _vm.PlayPauseCommand.ExecuteAsync(null); // from outside the selection: starts at its start
        Assert.True(_vm.IsPlaying, _vm.Status);
        Assert.Equal(0.5, _vm.Position);
        Assert.Equal(0, await Step()); // 0.75 s: dark
        Assert.Equal(1, await Step(), 3); // 1 s: lit
        _vm.Tick();
        Assert.Equal(1, _vm.Position);
        await Step();
        await Step(); // 1.5 s: the end of the selection
        _vm.Tick();
        Assert.Equal(0.5, _vm.Position);
        Assert.True(_vm.IsPlaying);
        Assert.True(_vm.IsOutputOn);
        Assert.Equal(0, await Step()); // 0.75 s again: the lights went back too
        Assert.Equal(1, await Step(), 3);

        // Switched off, playback runs on past the end of the selection.
        _vm.LoopSelection = false;
        await Step();
        await Step();
        await Step();
        _vm.Tick();
        Assert.Equal(1.75, _vm.Position);

        // Another timeline: the selection was drawn on this one.
        _vm.AddTimelineCommand.Execute(null);
        Assert.Null(_vm.LoopRange);
    }

    [Fact]
    public async Task With_music_the_loop_selection_snaps_to_beats_and_sends_the_music_back_each_time_round()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        _vm.SetLoopRange(2.1, 4.1);
        var (from, to) = _vm.LoopRange!.Value;
        Assert.Equal((TimelineViewModel.NearestBeat(2.1, _vm.Music!.Beats), TimelineViewModel.NearestBeat(4.1, _vm.Music.Beats)), (from, to));

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_player.IsPlaying);
        Assert.Equal(from, _player.PositionSeconds);

        _player.PositionSeconds = to + 0.02;
        _vm.Tick();
        Assert.Equal(from, _player.PositionSeconds);
        Assert.Equal(from, _vm.Position);
        Assert.True(_vm.IsPlaying);

        _player.IsPlaying = false; // the song ended inside the selection
        _vm.Tick();
        Assert.True(_player.IsPlaying);
        Assert.Equal(from, _player.PositionSeconds);
        Assert.True(_vm.IsOutputOn);

        // The sound device went away: the loop ends and says why, once.
        (_player.IsPlaying, _player.PlayFails) = (false, "The sound device is gone.");
        var said = new List<string>();
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(_vm.Status)) said.Add(_vm.Status); };
        for (int i = 0; i < 5; i++) _vm.Tick();
        Assert.False(_vm.IsPlaying);
        Assert.Equal(["The sound device is gone."], said);
    }

    [Fact]
    public async Task A_clip_takes_a_formula_keys_with_easing_and_balls_and_undo_takes_them_back()
    {
        var clip = Solid(0);
        Brightness.Kind = ParamKind.Formula;
        Brightness.Formula = "0.25 + 0.25 * t";
        await Start();
        Assert.Equal(0.5f, await At(1));
        Brightness.Formula = "0.25 +"; // broken: dark, and it says why
        Assert.NotNull(Brightness.FormulaError);
        Assert.Equal(0f, await At(1));

        Brightness.Kind = ParamKind.Keyframes;
        Brightness.Keys[0].Value = 0.25;
        Brightness.Keys[0].Easing = Easing.Hold;
        Assert.True(Brightness.SetAt(1, 0.75f));
        Assert.Equal([new Keyframe(0, 0.25f, Easing.Hold), new Keyframe(1, 0.75f)], ((KeyframeParam)clip.Clip.Content.Params["brightness"]).Keys);
        Assert.Equal(0.25f, await At(0.5)); // a hard cut
        Assert.Equal(0.75f, await At(1));
        _vm.UndoCommand.Execute(null); // the edits since the lights were started are one step
        Assert.Equal(new ExpressionParam("0.25 + 0.25 * t"), _vm.Clips.Single().Clip.Content.Params["brightness"]);
        _vm.Select(_vm.Clips.Single());
        Assert.Equal((ParamKind.Formula, "0.25 + 0.25 * t", null), (Brightness.Kind, Brightness.Formula, Brightness.FormulaError));

        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == "balls");
        _vm.SeekCommand.Execute(4.0);
        _vm.AddClipCommand.Execute(null);
        Balls Content() => (Balls)_vm.Clips.Single(c => c.Clip.Start == 4).Clip.Content;
        _vm.Editor!.AddBallCommand.Execute(null);
        Assert.Equal((2, 2), (Content().Colors.Count, _vm.Editor.Balls.Count));
        _vm.Editor.Balls[1].ColorHex = "#FF0000";
        Assert.Equal(new Rgb(1, 0, 0), Content().Colors[1]);
        _vm.UndoCommand.Execute(null);
        Assert.Single(Content().Colors);
        _vm.Select(_vm.Clips.Single(c => c.Clip.Start == 4));
        Assert.Single(_vm.Editor!.Balls);
    }

    [Fact]
    public void The_parameters_to_expose_follow_the_balls_and_are_named_by_ball()
    {
        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == "balls");
        _vm.AddClipCommand.Execute(null);
        _vm.GroupSelectionCommand.Execute(null);
        EditGroupClip(() =>
        {
            Assert.Equal(Balls.ParamNames.Order().Select(n => "1." + n), _vm.ExposableParams);
            _vm.SelectedExposable = "1.radius";
            for (int k = 2; k <= 10; k++) _vm.Editor!.AddBallCommand.Execute(null);
            Assert.Equal(70, _vm.ExposableParams.Count);
            Assert.Equal(("1.radius", "2.brightness", "10.z"), (_vm.SelectedExposable, _vm.ExposableParams[7], _vm.ExposableParams[^1])); // by ball, 10 after 9
            Assert.Equal(("Ball 10 z", "speed", "1.5"), (BallViewModel.ParamLabel("10.z"), BallViewModel.ParamLabel("speed"), BallViewModel.ParamLabel("1.5")));

            _vm.SelectedExposable = "10.z";
            _vm.ExposeCommand.Execute(null);
            Assert.EndsWith(" Ball 10 z", _vm.Exposed.Single().Name);
            Assert.Equal("10.z", _vm.Exposed.Single().ParamName);
            _vm.Editor!.RemoveBallCommand.Execute(null);
            Assert.Equal(63, _vm.ExposableParams.Count);
            Assert.Equal("1.brightness", _vm.SelectedExposable); // the one that was chosen is gone
        });
    }

    [Fact]
    public async Task A_track_shown_as_white_light_loses_its_colors_and_undo_brings_them_back()
    {
        Solid(0);
        _vm.Editor!.ColorHex = "#FF0000";
        await Start();
        await At(1);
        Assert.Equal(new Rgb(1, 0, 0), _vm.Colors![0]);

        _vm.Editor!.WhiteLight = true;
        Assert.True(_vm.Current!.Tracks[0].WhiteLight);
        await At(1);
        Assert.Equal(Rgb.White, _vm.Colors![0]);
        _vm.Select(null);
        Assert.True(_vm.Editor!.WhiteLight); // the track's editor shows it

        _vm.UndoCommand.Execute(null);
        Assert.False(_vm.Current!.Tracks[0].WhiteLight);
        await At(1);
        Assert.Equal(new Rgb(1, 0, 0), _vm.Colors![0]);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_right_button_draws_the_loop_selection_and_an_effect_is_dragged_from_the_list_onto_a_track()
    {
        var shell = TestShell.Create(_ws, _settings);
        var vm = shell.ShowPage!.Timeline;
        var window = new Avalonia.Controls.Window { Width = 1400, Height = 800, Content = new Views.MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        vm.AddTrackCommand.Execute(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var lanes = window.GetVisualDescendants().OfType<TimelineLanes>().Single();
        Point In(double x, double y) => lanes.TranslatePoint(new Point(x, y), window)!.Value;

        // Right-drag from 2 s to 5 s (60 pixels a second), across the rows.
        window.MouseDown(In(120, 70), MouseButton.Right);
        window.MouseMove(In(200, 90));
        window.MouseMove(In(300, 100));
        window.MouseUp(In(300, 100), MouseButton.Right);
        Assert.NotNull(vm.LoopRange);
        Assert.Equal(2, vm.LoopRange!.Value.From, 3);
        Assert.Equal(5, vm.LoopRange.Value.To, 3);
        Assert.Empty(vm.Clips);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // the lanes draw it
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        // Esc in a text box is the text box's: the selection stays.
        var lanesFocus = window.FocusManager!.GetFocusedElement();
        var name = window.GetVisualDescendants().OfType<ShowView>().Single().GetVisualDescendants().OfType<Avalonia.Controls.TextBox>().First(t => t.IsEffectivelyVisible);
        Assert.True(name.Focus());
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.NotNull(vm.LoopRange);
        Assert.True(lanesFocus!.Focus());

        // Esc clears it (the focus is in the lanes), and so does a right click.
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.Null(vm.LoopRange);
        window.MouseDown(In(60, 70), MouseButton.Right);
        window.MouseMove(In(180, 70));
        window.MouseUp(In(180, 70), MouseButton.Right);
        Assert.NotNull(vm.LoopRange);
        window.MouseDown(In(400, 70), MouseButton.Right);
        window.MouseUp(In(400, 70), MouseButton.Right);
        Assert.Null(vm.LoopRange);

        // The effect list shows every effect by name with a description and a demo that draws something.
        var library = window.GetVisualDescendants().OfType<EffectLibraryView>().Single();
        Assert.True(library.AllowDrag);
        var demos = library.GetVisualDescendants().OfType<EffectDemoView>().ToList();
        Assert.NotEmpty(demos);
        Assert.True(demos.Count < vm.Effects.Count); // only the rows in view exist
        Assert.All(demos, d => Assert.NotNull(d.Info));

        // Dropped at 4 s on the second track.
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(EffectLibraryViewModel.DragFormat, vm.Effects.First(e => e.TypeName == "fire")));
        var at = In(240, 56 + 40 + 10);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.DragEnter, data, DragDropEffects.Copy);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.DragOver, data, DragDropEffects.Copy);
        window.DragDrop(at, Avalonia.Input.Raw.RawDragEventType.Drop, data, DragDropEffects.Copy);
        var clip = vm.Clips.Single();
        Assert.IsType<Fire>(clip.Clip.Content);
        Assert.Equal(1, clip.TrackIndex);
        Assert.Equal(4, clip.Clip.Start, 3);
        Assert.Equal(TimelineViewModel.DroppedClipSeconds, clip.Clip.Duration, 3);
        vm.UndoCommand.Execute(null);
        Assert.Empty(vm.Clips);
        window.Close();
    }

    [Fact]
    public void Every_effect_demo_draws_on_its_sheet_and_modifiers_work_on_something_below()
    {
        Assert.Equal(EffectDemoView.Columns * EffectDemoView.Rows, EffectDemoView.Geometry.Count);
        foreach (var info in EffectRegistry.All)
        {
            var demo = new EffectDemoView { Info = info };
            bool lit = false;
            for (double t = 0; t < 4 && !lit; t += 1 / EffectDemoView.FramesPerSecond)
                foreach (var c in demo.RenderFrame(t))
                    lit |= c.R > 0.05f || c.G > 0.05f || c.B > 0.05f;
            Assert.True(lit, info.DisplayName + " stays dark in its demo");
        }
    }

    /// <summary>Plays a 6 s timeline of two clips on a real device, to its end. Skipped unless LIGHTSHOW_TWINKLY_IP is set.
    /// Leaves the device off.</summary>
    [Fact]
    public async Task Hardware_plays_a_timeline_of_two_clips_to_its_end_and_leaves_the_lights_off()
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
        var vm = new TimelineViewModel(_ws, new AppSettings { LastInstallationId = "hw" }, engine, post: a => a(), document: new ShowDocument(_ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a()));

        foreach (var (effect, start) in new[] { ("chase", 0.0), ("sparkle", 3.0) })
        {
            vm.SelectedEffect = vm.Effects.First(e => e.TypeName == effect);
            vm.SeekCommand.Execute(start);
            vm.AddClipCommand.Execute(null);
            vm.SelectedClip!.Duration = 3;
            vm.SelectedClip.FadeOut = 0.5;
        }
        vm.Length = 6;
        vm.SeekCommand.Execute(0.0);

        var sw = Stopwatch.StartNew();
        await vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlaying, vm.Status);
        string report = "";
        int lit = 0, frames = 0;
        while (vm.IsOutputOn && sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            if (engine.Outputs?.Values.FirstOrDefault() is { } output)
                report = $"sent {output.FramesSent}, dropped {output.FramesDropped}, errors {output.ErrorCount}";
            if (vm.Colors is { } colors)
            {
                frames++;
                if (colors.Any(c => c != Rgb.Black)) lit++;
            }
            vm.Tick(); // what the screen's timer does
        }
        await vm.StopCommand.ExecuteAsync(null);

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{device.Name}: {device.PixelCount} LEDs; played {sw.Elapsed.TotalSeconds:0.0} s to {vm.Position:0.00} s; {report}; lit in {lit} of {frames} looks; {vm.Status}");
        Assert.Equal(6, vm.Position, 2);
        Assert.Equal("Stopped. The lights are off.", vm.Status);
        Assert.False(vm.IsPlaying);
        Assert.True(lit > frames / 2);
        Assert.EndsWith("errors 0", report);
    }

    // ---- Without pressing Play ----

    [Fact]
    public void Without_output_the_rendering_shows_the_playheads_frame_and_follows_every_edit()
    {
        _vm.OnLights = false;
        Solid(2);
        Assert.Equal(1, _vm.Colors![0].R, 3);
        Brightness.Value = 0.25;
        Assert.Equal(0.25, _vm.Colors![0].R, 3);
        _vm.SeekCommand.Execute(1.0);
        Assert.Equal(0, _vm.Colors![0].R);
        _vm.StepFrame(4);
        Assert.Equal(0.25, _vm.Colors![0].R, 3);
        _vm.UndoCommand.Execute(null); // the brightness
        Assert.Equal(1, _vm.Colors![0].R, 3);
        _vm.UndoCommand.Execute(null); // the clip
        Assert.Equal(0, _vm.Colors![0].R);
        Assert.False(_vm.IsOutputOn);
        Assert.False(_engine.IsRunning);
    }

    [Fact]
    public async Task Moving_the_playhead_lights_the_lights_which_hold_its_frame_until_stop()
    {
        _vm.OnLights = false;
        Solid(2);
        _vm.OnLights = true;
        _vm.SeekCommand.Execute(3.0);
        await Until(() => _engine.IsRunning, "the lights to come on");
        Assert.False(_vm.IsPlaying);
        Assert.Equal(1, await Step(), 3);
        await Until(() => _device.SentFrames.Count + _device.SolidColors.Count > 0, "a frame on the device");
        Assert.Equal(TimelineViewModel.PausedText, _vm.Status);
        Brightness.Value = 0.25;
        Assert.Equal(0.25, await Step(), 3);

        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
        Assert.Equal(0.25, _vm.Colors![0].R, 3); // the rendering stays with the playhead
        _vm.SeekCommand.Execute(0.0);
        Assert.Equal(0, _vm.Colors![0].R);
        await _vm.LeaveAsync();
        _vm.SeekCommand.Execute(3.0); // nothing is lit from a screen that does not show
        Assert.False(_vm.IsOutputOn);
    }

    [Fact]
    public async Task An_effect_dragged_from_the_list_onto_the_lanes_goes_on_lighting_where_it_was_dropped()
    {
        await _vm.PreviewEffect(Info("solid")); // the press that began the drag
        _vm.DropEffect(Info("solid"), 5, 0);
        Assert.Equal(5, _vm.Position); // where the new clip shows
        await _vm.PreviewEffect(null);   // the list loses the focus
        Assert.True(_vm.IsOutputOn);
        Brightness.Value = 0.5;
        Assert.Equal(0.5, await Step(), 3);
        _vm.DropEffect(Info("solid"), 4, 0); // ends where the other starts or lies over it: the playhead is in it or goes there
        Assert.InRange(_vm.Position, _vm.SelectedClip!.Start, _vm.SelectedClip.End);
    }

    [Fact]
    public async Task Lights_that_do_not_answer_are_tried_once_until_Play_is_pressed()
    {
        int tries = 0;
        var engine = new OutputEngine(new DeviceSession((_, _) => { tries++; throw new InvalidOperationException("No answer."); }, _time), _time, a => a());
        var vm = new TimelineViewModel(_ws, _settings, engine, time: _time, post: a => a(), document: _doc);
        vm.SeekCommand.Execute(1.0);
        await Until(() => !vm.IsOutputOn, "the start to fail");
        Assert.Contains("No answer.", vm.Status);
        int before = tries;
        Assert.True(before > 0);
        for (int i = 0; i < 5; i++) vm.SeekCommand.Execute(i * 1.0);
        Assert.Equal(before, tries);
        Assert.NotNull(vm.Colors); // the rendering works without them
        await vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(tries > before);
    }

    [Fact]
    public async Task Paused_the_lights_show_the_playheads_frame_and_not_the_one_the_speaker_delay_puts_before_it()
    {
        await Song();
        _vm.SnapToBeats = false;
        _engine.LatencySeconds = 0.3;
        Solid(4);
        await Until(() => _engine.IsRunning, "the lights to come on");
        Assert.Equal(1, await At(4), 3); // the clip's very start
    }

    [Fact]
    public async Task A_trail_held_while_paused_follows_an_edit_of_the_clip_below_it()
    {
        Solid(0);
        _vm.AddTrackCommand.Execute(null);
        _vm.SelectedEffect = Info("trail");
        _vm.AddClipCommand.Execute(null);
        _vm.SeekCommand.Execute(1.0);
        await Until(() => _engine.IsRunning, "the lights to come on");
        float before = await Step();
        _vm.Select(_vm.Clips.First(c => c.TrackIndex == 0));
        Brightness.Value = 0.25;
        Assert.True(await Step() < before);
    }

    // ---- Placing on the view ----

    private ClipViewModel Ripples(double start)
    {
        _vm.SelectedEffect = _vm.Effects.First(e => e.TypeName == "ripples");
        _vm.SeekCommand.Execute(start);
        _vm.AddClipCommand.Execute(null);
        return _vm.SelectedClip!;
    }

    /// <summary>One drag of the first handle through these places (meters; the LEDs fill a 1 m cube).</summary>
    private void Drag(params Vector3[] to)
    {
        for (int i = 0; i < to.Length; i++) _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, to[i], i == 0, false));
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, to[^1], false, true));
    }

    private Effect TheClip => _vm.Clips.Single().Clip.Content;

    [Fact]
    public void Dragging_a_keyframed_position_puts_a_key_at_the_playhead_and_each_drag_is_one_undo_step()
    {
        Ripples(2); // 2 to 4 s; x 0.5, y 1, z 0.5
        Assert.Equal(new Vector3(0.5f, 1, 0.5f), Assert.Single(_vm.Handles!).Position);
        _vm.Editor!.Params.First(p => p.Name == "x").Kind = ParamKind.Keyframes; // a key at the clip's start

        _vm.SeekCommand.Execute(3.0);
        Drag(new Vector3(0.25f, 0.5f, 0.5f), new Vector3(0.75f, 0.25f, 0.5f));
        Assert.Equal([new Keyframe(0, 0.5f), new Keyframe(1, 0.75f)], ((KeyframeParam)TheClip.Params["x"]).Keys);
        Assert.Equal(new ConstantParam(0.25f), TheClip.Params["y"]);
        Assert.Equal(new Vector3(0.75f, 0.25f, 0.5f), _vm.Handles![0].Position);

        // The handle is where the effect is at the playhead; before the clip, where it starts.
        _vm.SeekCommand.Execute(2.5);
        Assert.Equal(0.625f, _vm.Handles![0].Position.X, 4);
        _vm.SeekCommand.Execute(0.0);
        Assert.Equal(0.5f, _vm.Handles![0].Position.X, 4);

        _vm.SeekCommand.Execute(3.5);
        Drag(new Vector3(0.1f, 0.6f, 0.5f), new Vector3(0.2f, 0.7f, 0.5f), new Vector3(1f, 0.75f, 0.5f));
        Assert.Equal([new Keyframe(0, 0.5f), new Keyframe(1, 0.75f), new Keyframe(1.5, 1f)], ((KeyframeParam)TheClip.Params["x"]).Keys);

        _vm.UndoCommand.Execute(null); // the second drag
        Assert.Equal([new Keyframe(0, 0.5f), new Keyframe(1, 0.75f)], ((KeyframeParam)TheClip.Params["x"]).Keys);
        Assert.Equal(new ConstantParam(0.25f), TheClip.Params["y"]);
        _vm.UndoCommand.Execute(null); // the first
        Assert.Equal([new Keyframe(0, 0.5f)], ((KeyframeParam)TheClip.Params["x"]).Keys);
        Assert.Equal(new ConstantParam(1f), TheClip.Params["y"]);
        _vm.UndoCommand.Execute(null); // making x keyframes
        Assert.Equal(new ConstantParam(0.5f), TheClip.Params["x"]);
    }

    [Fact]
    public void A_balls_circle_has_its_real_size_and_the_leds_it_or_a_mask_can_reach_are_marked()
    {
        _vm.OnLights = false;
        _vm.SelectedEffect = Info("balls");
        _vm.AddClipCommand.Execute(null);
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, Vector3.Zero, true, true)); // on the first LED of the 1 m cube
        Assert.Equal(0.2f, Assert.Single(_vm.Handles!).Radius, 4);
        Assert.Equal([0], Marked());
        _vm.Editor!.Balls[0].Params.First(p => p.Label == "Radius").Value = 1.1;
        Assert.Equal(1.1f, _vm.Handles![0].Radius, 4);
        Assert.Equal([0, 1, 2, 4], Marked()); // and the three beside it
        Assert.Equal([0, 1, 2, 4], Enumerable.Range(0, Leds).Where(i => _vm.Colors![i].R > 0)); // which are the ones it lights
        _vm.Editor.Balls[0].Params.First(p => p.Label == "Inner").Value = 0.5;
        Assert.Equal([1, 2, 4], Marked());

        _vm.SelectedTrack!.Track.Mask = new HeightBandMask(0.5f, 1f);
        _vm.Select(null);
        _vm.Select(_vm.Clips.Single());
        Assert.Equal([2], Marked());

        Solid(0); // on the same track, so only the mask limits it
        Assert.Equal([2, 3, 6, 7], Marked());
        // The masks belong to the track: they show without a clip too.
        _vm.Select(null);
        Assert.Equal([2, 3, 6, 7], Marked());
        Assert.NotNull(_vm.MaskLines);
        _vm.SelectedTrack!.Track.Mask = null;
        _vm.Select(null);
        Assert.Null(_vm.Area);
        Assert.Null(_vm.MaskLines);
        _vm.Select(_vm.Clips.Last());
        Assert.Null(_vm.Area); // everywhere: nothing to mark

        int[] Marked() => [.. Enumerable.Range(0, Leds).Where(i => _vm.Area![i])];
    }

    [Fact]
    public void A_drag_that_starts_while_playing_keeps_its_time_and_a_formula_is_refused()
    {
        Ripples(2);
        var x = _vm.Editor!.Params.First(p => p.Name == "x");
        x.Kind = ParamKind.Keyframes;
        _vm.SeekCommand.Execute(3.0);
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, new Vector3(0.25f, 1, 0.5f), true, false));
        _vm.SeekCommand.Execute(3.5); // the playhead moved on meanwhile
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, new Vector3(1f, 1, 0.5f), false, true));
        Assert.Equal([new Keyframe(0, 0.5f), new Keyframe(1, 1f)], ((KeyframeParam)TheClip.Params["x"]).Keys);

        x.Kind = ParamKind.Formula;
        var formula = TheClip.Params["x"];
        Drag(new Vector3(0f, 0.5f, 0.5f));
        Assert.Equal("This position follows a formula or the music; change it in the parameters.", _vm.Status);
        Assert.Equal(formula, TheClip.Params["x"]);

        _vm.Select(null);
        Assert.Null(_vm.Handles);
        Assert.False(_vm.IsFlat);
    }

    [Fact]
    public async Task Dragging_a_handle_pauses_playback()
    {
        Ripples(0);
        _vm.Length = 3;
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, new Vector3(0.25f, 1, 0.5f), true, false));
        Assert.False(_vm.IsPlaying); // else the ring would run away from the pointer with the playhead
        _vm.MoveHandleCommand.Execute(new LightShow.App.Controls.HandleDrag(0, new Vector3(0.25f, 1, 0.5f), false, true));
        Assert.False(_vm.IsPlaying);
    }

    [Fact]
    public void Handles_are_not_handed_out_again_while_they_stay_where_they_are()
    {
        Ripples(2);
        _vm.SeekCommand.Execute(2.5);
        var handles = _vm.Handles;
        _vm.SeekCommand.Execute(3.0);
        Assert.Same(handles, _vm.Handles);

        TheClip.Params["x"] = new ConstantParam(float.NaN); // nowhere
        _vm.SeekCommand.Execute(3.25);
        handles = _vm.Handles;
        Assert.NotNull(handles);
        _vm.SeekCommand.Execute(3.5);
        Assert.Same(handles, _vm.Handles);
    }
    private EffectInfo Info(string type) => _vm.Effects.First(e => e.TypeName == type);

    [Fact]
    public async Task An_effect_clicked_in_the_list_plays_on_the_lights_until_the_list_loses_focus()
    {
        // Output off: the click switches it on, losing the focus switches the lights off again.
        await _vm.PreviewEffect(Info("solid"));
        Assert.True(_vm.IsOutputOn, _vm.Status);
        Assert.Equal(1, await Step(), 3);
        await Until(() => _device.SentFrames.Count + _device.SolidColors.Count > 0, "a frame on the device");
        await _vm.PreviewEffect(null);
        Assert.False(_vm.IsOutputOn);
        Assert.True(_device.IsOff);

        // Output on, holding the playhead's frame: that frame comes back.
        Solid(0);
        Brightness.Value = 0.5;
        await Start();
        Assert.Equal(0.5, await At(1), 3);
        await _vm.PreviewEffect(Info("solid"));
        Assert.Equal(1, await Step(), 3);
        await _vm.PreviewEffect(null);
        Assert.True(_vm.IsOutputOn);
        Assert.Equal(0.5, await Step(), 3);
        await _vm.StopCommand.ExecuteAsync(null);

        // Stop while it previews: off, and the focus leaving later changes nothing.
        await _vm.PreviewEffect(Info("solid"));
        await _vm.StopCommand.ExecuteAsync(null);
        Assert.True(_device.IsOff);
        await _vm.PreviewEffect(null);
        Assert.False(_vm.IsOutputOn);

        // Leaving the screen ends it too.
        await _vm.PreviewEffect(Info("solid"));
        await _vm.LeaveAsync();
        Assert.False(_vm.IsOutputOn);
        Assert.True(_device.IsOff);

        // No installation: a reason, no output.
        _vm.Selected = null;
        await _vm.PreviewEffect(Info("solid"));
        Assert.False(_vm.IsOutputOn);
        Assert.Contains("installation", _vm.Status);
    }

    [Fact]
    public async Task Play_ends_the_list_preview_and_a_playing_timeline_pauses_for_one()
    {
        Solid(0);
        Brightness.Value = 0.5;
        await _vm.PreviewEffect(Info("solid"));
        Assert.Equal(1, await Step(), 3);

        await _vm.PlayPauseCommand.ExecuteAsync(null); // Play: the timeline shows, not the preview
        Assert.True(_vm.IsPlaying);
        Assert.Equal(0.5, await Step(), 3);
        await _vm.PreviewEffect(null); // the focus leaves later: nothing to end, it plays on
        Assert.True(_vm.IsPlaying);
        Assert.True(_vm.IsOutputOn);
        Assert.Equal(0.5, await Step(), 3);

        await _vm.PreviewEffect(Info("solid")); // clicked while it plays: the playhead stops for it
        Assert.False(_vm.IsPlaying);
        Assert.Equal(1, await Step(), 3);
        await _vm.PreviewEffect(null);
        Assert.True(_vm.IsOutputOn);
        Assert.Equal(0.5, await Step(), 3); // the playhead's frame is held again
    }

    [Fact]
    public async Task The_tilt_wheel_steps_the_playhead_by_a_quarter_second_or_by_beats_when_snapping_to_music()
    {
        _vm.StepPlayhead(1);
        Assert.Equal(0.25, _vm.Position);
        _vm.StepPlayhead(2);
        Assert.Equal(0.75, _vm.Position);
        _vm.StepPlayhead(-1);
        Assert.Equal(0.5, _vm.Position);
        _vm.StepPlayhead(-9);
        Assert.Equal(0, _vm.Position);
        _vm.SeekCommand.Execute(_vm.Length - 0.1);
        _vm.StepPlayhead(1);
        Assert.Equal(_vm.Length, _vm.Position);

        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        double[] beats = [.. _vm.Analysis!.Beats.Where(b => b > 1e-3)];
        Assert.True(beats.Length > 5, _vm.Status);
        _vm.SeekCommand.Execute(0.0);
        _vm.StepPlayhead(1);
        Assert.Equal(beats[0], _vm.Position);
        _vm.StepPlayhead(2);
        Assert.Equal(beats[2], _vm.Position);
        _vm.StepPlayhead(-1);
        Assert.Equal(beats[1], _vm.Position);
        _vm.SeekCommand.Execute((beats[1] + beats[2]) / 2); // between two beats
        _vm.StepPlayhead(-1);
        Assert.Equal(beats[1], _vm.Position);
        _vm.SeekCommand.Execute((beats[1] + beats[2]) / 2);
        _vm.StepPlayhead(1);
        Assert.Equal(beats[2], _vm.Position);
        _vm.StepPlayhead(-99); // the very start counts as a beat
        Assert.Equal(0, _vm.Position);
        _vm.StepPlayhead(999);
        Assert.Equal(_vm.Length, _vm.Position);

        _vm.SnapToBeats = false;
        _vm.SeekCommand.Execute(1.0);
        _vm.StepPlayhead(1);
        Assert.Equal(1.25, _vm.Position);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void In_the_lanes_the_tilt_wheel_moves_the_playhead_and_the_main_wheel_still_scrolls_and_zooms()
    {
        var shell = TestShell.Create(_ws, _settings);
        var vm = shell.ShowPage!.Timeline;
        var window = new Avalonia.Controls.Window { Width = 1400, Height = 800, Content = new Views.MainView { DataContext = shell } };
        window.Show();
        shell.NavigateCommand.Execute("Show");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var lanes = window.GetVisualDescendants().OfType<TimelineLanes>().Single();
        Point In(double x, double y) => lanes.TranslatePoint(new Point(x, y), window)!.Value;

        window.MouseWheel(In(200, 70), new Avalonia.Vector(-1, 0)); // tilted right: forwards
        Assert.Equal(0.25, vm.Position);
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-2, 0));
        Assert.Equal(0.75, vm.Position);
        window.MouseWheel(In(200, 70), new Avalonia.Vector(1, 0));
        Assert.Equal(0.5, vm.Position);

        // A trackpad sends small parts of a notch: they add up to whole steps.
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-0.4, 0));
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-0.4, 0));
        Assert.Equal(0.5, vm.Position);
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-0.4, 0));
        Assert.Equal(0.75, vm.Position);
        window.MouseWheel(In(200, 70), new Avalonia.Vector(1.5, 0));
        Assert.Equal(0.5, vm.Position);
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-0.5, 1)); // mostly up: scrolls (already at the start), no step
        window.MouseWheel(In(200, 70), new Avalonia.Vector(-0.5, 1));
        Assert.Equal(0.5, vm.Position);

        window.MouseWheel(In(200, 70), new Avalonia.Vector(0, 1), RawInputModifiers.Control); // zooms
        Assert.Equal(75, vm.Zoom, 3);
        Assert.Equal(0.5, vm.Position);
        vm.Zoom = 60;
        window.MouseWheel(In(200, 70), new Avalonia.Vector(0, -1)); // scrolls 80 pixels on
        Assert.Equal(0.5, vm.Position);
        window.MouseDown(In(60, 10), MouseButton.Left); // the top band: the playhead goes where the click is
        window.MouseUp(In(60, 10), MouseButton.Left);
        Assert.Equal(200 / 60.0 - 200 / 75.0 + 80 / 60.0 + 1, vm.Position, 3); // where the zoom and the wheel left the view, plus 60 pixels
    }

    private async Task<double[]> Song()
    {
        string song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(song, [1, 2, 3]);
        await _vm.LoadMusicAsync(song);
        Assert.True(_vm.Analysis!.Beats.Length > 5, _vm.Status);
        return _vm.Analysis.Beats;
    }

    [Fact]
    public void The_clock_shows_minutes_seconds_and_hundredths()
    {
        Assert.Equal("0:00.00", TimelineViewModel.Clock(0));
        Assert.Equal("1:01.50", TimelineViewModel.Clock(61.5));
        Assert.Equal("1:00.00", TimelineViewModel.Clock(59.999));
        Assert.Equal("1:00.00", TimelineViewModel.Clock(59.996));
        Assert.Equal("10:00.00", TimelineViewModel.Clock(600));
    }

    [Fact]
    public async Task A_frame_step_pauses_moves_one_frame_and_the_lights_hold_it()
    {
        _vm.Length = 10;
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _time.Advance(TimeSpan.FromSeconds(1)); _vm.Tick();
        _vm.StepFrame(1);
        Assert.False(_vm.IsPlaying);
        Assert.True(_vm.IsOutputOn);
        Assert.True(_engine.IsRunning);
        Assert.Equal(1.25, _vm.Position, 6);
        Assert.Equal(5, _vm.FrameNumber);
        Assert.Equal("frame 5", _vm.FrameText);
        Assert.Equal("0:01.25 / 0:10.00", _vm.TimeText);
        _time.Advance(TimeSpan.FromSeconds(1)); _vm.Tick();
        Assert.Equal(1.25, _vm.Position, 6); // held
        _vm.StepFrame(-1);
        Assert.Equal(1.0, _vm.Position, 6);
    }

    [Fact]
    public void Frame_steps_stop_at_the_ends()
    {
        _vm.StepFrame(-1);
        Assert.Equal(0, _vm.Position);
        _vm.SeekCommand.Execute(_vm.Length - 0.1);
        _vm.StepFrame(1);
        Assert.Equal(_vm.Length, _vm.Position);
    }

    [Fact]
    public void The_frame_number_follows_the_frame_rate()
    {
        var raised = new List<string?>();
        _vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        _vm.Length = 10;
        _vm.SeekCommand.Execute(1.0);
        Assert.Equal(4, _vm.FrameNumber);
        Assert.Contains(nameof(TimelineViewModel.FrameText), raised);
        raised.Clear();
        _vm.Fps = 10;
        Assert.Equal(0.1, _vm.FrameSeconds, 9);
        Assert.Equal(10, _vm.FrameNumber);
        Assert.Contains(nameof(TimelineViewModel.FrameNumber), raised);
        Assert.Contains(nameof(TimelineViewModel.FrameText), raised);
    }

    [Fact]
    public async Task Shift_steps_go_from_beat_to_beat_or_by_a_second()
    {
        _vm.Length = 10;
        _vm.StepBeat(1);
        Assert.Equal(1, _vm.Position);
        _vm.StepBeat(-1);
        Assert.Equal(0, _vm.Position);

        var beats = await Song();
        _vm.SnapToBeats = false; // the snap switch is for the wheel
        _vm.SeekCommand.Execute(0.3);
        _vm.StepBeat(1);
        Assert.Equal(beats.First(b => b > 0.3 + 1e-6), _vm.Position);

        await _vm.PlayPauseCommand.ExecuteAsync(null);
        double from = _vm.Position;
        _vm.StepBeat(1);
        Assert.True(_vm.IsPlaying);
        Assert.Equal(beats.First(b => b > from + 1e-6), _vm.Position);
    }

    [Fact]
    public async Task The_music_meters_follow_the_timelines_playback()
    {
        await Song();
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        _player.PositionSeconds = 2;
        _vm.Tick();
        Assert.Equal(2, _vm.MusicPlayer!.Position);
        Assert.Equal((double)_vm.MusicPlayer.Analysis!.At(2).Level, _vm.MusicPlayer.Level);
        Assert.Equal((double)_vm.MusicPlayer.Analysis.At(2).Bass, _vm.MusicPlayer.Bass);
    }

    [Fact]
    public async Task Beat_and_spectrum_tracks_are_added_in_one_step()
    {
        Assert.False(_vm.HasMusic);
        Assert.False(_vm.AddMusicTracksCommand.CanExecute(null));
        await Song();
        Assert.True(_vm.AddMusicTracksCommand.CanExecute(null));
        int before = _vm.Current!.Tracks.Count;

        _vm.AddMusicTracksCommand.Execute(null);
        var tracks = _vm.Current.Tracks;
        Assert.Equal(before + 2, tracks.Count);
        Assert.Equal(before + 2, _vm.Tracks.Count);
        Assert.Equal(["Spectrum", "Beat"], tracks.Skip(before).Select(t => t.Name));
        Clip spectrum = tracks[^2].Clips.Single(), beat = tracks[^1].Clips.Single();
        Assert.IsType<SpectrumByHeight>(spectrum.Content);
        Assert.IsType<BeatPulse>(beat.Content);
        Assert.Equal(_vm.Length, spectrum.Duration);
        Assert.Equal(_vm.Length, beat.Duration);
        Assert.Equal(BlendMode.Add, tracks[^1].Blend);

        _vm.UndoCommand.Execute(null);
        Assert.Equal(before, _vm.Current!.Tracks.Count);
    }

    [Fact]
    public async Task When_the_music_cannot_start_the_lights_do_not_stay_on()
    {
        await Song();
        _player.PlayFails = "No audio output.";
        await _vm.PlayPauseCommand.ExecuteAsync(null);

        Assert.False(_vm.IsPlaying);
        Assert.False(_vm.IsOutputOn);
        Assert.False(_engine.IsRunning);
        Assert.Equal("No audio output.", _vm.Status);
    }

    [Fact]
    public void Frame_steps_land_on_whole_frames()
    {
        _vm.Length = 10;
        _vm.SeekCommand.Execute(1.1); // a click between two frames
        _vm.StepFrame(1);
        Assert.Equal(1.25, _vm.Position, 9);
        _vm.SeekCommand.Execute(1.1);
        _vm.StepFrame(-1);
        Assert.Equal(1.0, _vm.Position, 9); // the start of the frame it was in

        _vm.SeekCommand.Execute(0.0);
        _vm.Fps = 30;
        for (int i = 0; i < 100; i++) _vm.StepFrame(1);
        Assert.Equal(100, _vm.FrameNumber);
        for (int i = 0; i < 100; i++) _vm.StepFrame(-1);
        Assert.Equal(0, _vm.FrameNumber);
        Assert.Equal(0, _vm.Position);

        _vm.Fps = double.NaN;
        Assert.True(double.IsFinite(_vm.FrameSeconds));
        _vm.StepFrame(1);
        Assert.Equal(_vm.FrameSeconds, _vm.Position, 9);
    }

    [Fact]
    public async Task Frame_steps_at_the_ends_pause_and_hold_the_frame()
    {
        _vm.Length = 10;
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _vm.StepFrame(-1); // at 0, playing
        Assert.False(_vm.IsPlaying);
        Assert.Equal(0, _vm.Position);

        _vm.SeekCommand.Execute(_vm.Length);
        _vm.StepFrame(1);
        Assert.Equal(_vm.Length, _vm.Position);
        Assert.True(_vm.IsOutputOn);
        Assert.True(_engine.IsRunning);
    }

    [Fact]
    public async Task Steps_while_playing_start_from_where_the_playback_is_now()
    {
        _vm.Length = 10;
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        _time.Advance(TimeSpan.FromSeconds(1)); // no tick since: the playhead shown is still at 0
        _vm.StepFrame(1);
        Assert.Equal(1.25, _vm.Position, 6);
        await _vm.StopCommand.ExecuteAsync(null);

        var beats = await Song();
        await _vm.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_vm.IsPlaying, _vm.Status);
        _player.PositionSeconds = 3.1;
        _vm.StepBeat(1);
        Assert.Equal(beats.First(b => b > 3.1 + 1e-6), _vm.Position);
    }

    [Fact]
    public async Task Beats_skipped_by_moving_the_playhead_do_not_count()
    {
        await Song();
        _vm.Tick();
        int before = _vm.MusicPlayer!.BeatCount;
        _vm.SeekCommand.Execute(5.0);
        _vm.Tick();
        _vm.StepBeat(4);
        _vm.Tick();
        Assert.Equal(before, _vm.MusicPlayer.BeatCount);
        Assert.Equal(_vm.Position, _vm.MusicPlayer.Position);
    }

    [Fact]
    public void The_key_strips_span_the_clip()
    {
        var clip = Solid(0);
        clip.Duration = 6;
        _vm.Select(null);
        _vm.Select(clip); // the panel is built for the clip as it is now
        Assert.Equal(6, Brightness.Span);
        clip.Duration = 3;
        Assert.Equal(3, Brightness.Span); // also when its length changes
    }
}
