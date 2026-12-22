using LightShow.App.Pages;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class ShowDocumentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-doc-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _time = new();
    private readonly ShowDocument _doc;
    private int _autosaves;
    private readonly EffectTestViewModel _effects;
    private readonly TimelineViewModel _timeline;
    private readonly OutputEngine _engine;

    public ShowDocumentTests()
    {
        _ws = Workspace.Open(_root);
        _doc = new ShowDocument(_ws, _time, a => a());
        _doc.Autosaved += () => Interlocked.Increment(ref _autosaves);
        var engine = _engine = new OutputEngine(new DeviceSession((_, _) => new VirtualDevice("dev", 8)), post: a => a());
        _effects = new EffectTestViewModel(_ws, new AppSettings(), engine, post: a => a(), document: _doc);
        _timeline = new TimelineViewModel(_ws, new AppSettings(), engine, post: a => a(), document: _doc);
    }

    [Fact]
    public async Task Another_show_becoming_open_switches_off_what_played()
    {
        _ws.SaveInstallation("a", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Tree", 8, ColorFormat.Rgb)]));
        _timeline.Refresh();
        _effects.ShowName = "Kept";
        _effects.SaveShowCommand.Execute(null);
        await _timeline.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(_timeline.IsOutputOn && _engine.IsRunning, _timeline.Status);

        // Opened from the top bar, which uses the Effects screen's commands: the timeline that plays is not asked.
        _effects.SelectedShowName = "Kept";
        await _effects.LoadShowCommand.ExecuteAsync(null);

        Assert.False(_timeline.IsOutputOn);
        Assert.False(_timeline.IsPlaying);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_engine.IsRunning)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the engine to stop");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    public void Dispose()
    {
        _doc.Writing.Wait(TimeSpan.FromSeconds(10)); // an autosave on its way holds a file in the folder
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Edits_on_either_screen_make_the_show_dirty_and_new_or_open_ask_before_they_throw_them_away()
    {
        Assert.False(_doc.IsDirty); // the layer a new show starts with is not an edit
        _effects.ShowName = "Kept";
        _effects.SaveShowCommand.Execute(null);
        Assert.False(_doc.IsDirty);

        _effects.AddLayerCommand.Execute(null);
        Assert.True(_doc.IsDirty);
        _effects.SaveShowCommand.Execute(null);
        Assert.False(_doc.IsDirty);
        _timeline.AddTrackCommand.Execute(null);
        Assert.True(_doc.IsDirty);

        await _effects.NewShowCommand.ExecuteAsync(null);
        Assert.Contains("not saved", _doc.ConfirmText);
        Assert.Equal("Kept", _doc.Name); // nothing happened yet
        _doc.DismissCommand.Execute(null);
        Assert.Null(_doc.ConfirmText);
        Assert.Equal(2, _doc.Show.Timelines[0].Tracks.Count);

        _effects.SelectedShowName = "Kept";
        await _effects.LoadShowCommand.ExecuteAsync(null);
        Assert.Contains("Open 'Kept' anyway?", _doc.ConfirmText);
        await _doc.ConfirmCommand.ExecuteAsync(null);
        Assert.Null(_doc.ConfirmText);
        Assert.False(_doc.IsDirty);
        Assert.Single(_doc.Show.Timelines[0].Tracks); // as saved

        _effects.SelectedScene!.Name = "Renamed";
        Assert.True(_doc.IsDirty);
        await _effects.NewShowCommand.ExecuteAsync(null);
        await _doc.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal("Show 1", _effects.ShowName);
        Assert.False(_doc.IsDirty);
    }

    [Fact]
    public void Saving_over_a_show_that_is_not_the_open_one_asks_first()
    {
        _ws.SaveShow("Show 1", new Show { Scenes = [new Scene { Name = "Precious" }] });
        _effects.AddLayerCommand.Execute(null);

        _effects.SaveShowCommand.Execute(null); // a new show, still called "Show 1"
        Assert.Contains("already saved", _doc.ConfirmText);
        Assert.Equal("Precious", _ws.LoadShow("Show 1").Scenes[0].Name);
        _doc.DismissCommand.Execute(null);
        Assert.Equal("Precious", _ws.LoadShow("Show 1").Scenes[0].Name);
        Assert.True(_doc.IsDirty);

        _effects.ShowName = "Mine";
        _effects.SaveShowCommand.Execute(null); // a free name: no question
        Assert.Null(_doc.ConfirmText);
        _effects.SaveShowCommand.Execute(null); // and again over itself
        Assert.Null(_doc.ConfirmText);

        _effects.ShowName = "show 1"; // the file system does not tell the two apart
        _effects.SaveShowCommand.Execute(null);
        Assert.NotNull(_doc.ConfirmText);
        _doc.ConfirmCommand.Execute(null);
        Assert.Equal("Scene 1", _ws.LoadShow("Show 1").Scenes[0].Name);
        Assert.Contains("Saved", _effects.Status);
    }

    /// <summary>Lets the autosave delay pass and waits for the write it starts.</summary>
    private async Task Autosaved()
    {
        int before = Volatile.Read(ref _autosaves);
        _time.Advance(ShowDocument.AutosaveDelay);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _autosaves) == before)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "No autosave was written.");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void The_effect_list_white_light_a_base_expression_and_a_dropped_clip_are_edits_and_the_loop_selection_is_not()
    {
        void Clean()
        {
            _effects.SaveShowCommand.Execute(null);
            Assert.False(_doc.IsDirty);
        }
        _effects.ShowName = "Kept";
        Clean();

        _timeline.SetLoopRange(1, 3);
        _timeline.LoopSelection = false;
        _timeline.ClearLoopRangeCommand.Execute(null);
        _effects.Library.Search = "fire";
        _effects.Library.Selected = _effects.Library.Items[0];
        Assert.False(_doc.IsDirty);

        _effects.Library.Activate(_effects.Library.Items[0]); // a double click: a new layer
        Assert.True(_doc.IsDirty);
        Clean();

        _effects.SelectedLayer!.WhiteLight = true;
        Assert.True(_doc.IsDirty);
        Clean();

        _effects.SelectedEffect = _effects.Effects.First(e => e.TypeName == "expression");
        _effects.AddLayerCommand.Execute(null);
        Clean();
        _effects.SelectedLayer!.Base = "h";
        Assert.True(_doc.IsDirty);
        Clean();

        _timeline.DropEffect(_timeline.Effects[0], 2, 0);
        Assert.True(_doc.IsDirty);
        Clean();
        _timeline.Editor!.WhiteLight = true; // the track's
        Assert.True(_doc.IsDirty);
    }

    [Fact]
    public async Task A_burst_of_changes_is_one_autosave_a_second_later_and_closing_or_a_question_writes_at_once()
    {
        _effects.ShowName = "Party";
        for (int i = 0; i < 100; i++) _doc.Touch(); // a drag
        Assert.Null(_ws.AutosaveName()); // nothing is written while the changes come
        await Autosaved();
        Assert.Equal(1, _autosaves);
        Assert.Equal("Party", _ws.AutosaveName());
        _time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, _autosaves); // and nothing more without a change

        // A rename alone reaches the autosave too.
        _effects.ShowName = "Party 2";
        await Autosaved();
        Assert.Equal("Party 2", _ws.AutosaveName());

        // Closing does not wait for the timer.
        _effects.AddLayerCommand.Execute(null);
        int layers = _doc.Show.Scenes[0].Layers.Count;
        var shell = new ShellViewModel([_effects, _timeline], new StartupInfo(), document: _doc);
        Assert.False(shell.CanClose(() => { }));
        Assert.Equal(layers, _ws.LoadAutosave().Scenes[0].Layers.Count);
        _doc.DismissCommand.Execute(null);

        // Nor does the question before New, and a save ends it: the timer that was running writes nothing.
        _effects.AddLayerCommand.Execute(null);
        await _effects.NewShowCommand.ExecuteAsync(null);
        Assert.Equal(layers + 1, _ws.LoadAutosave().Scenes[0].Layers.Count);
        _doc.DismissCommand.Execute(null);
        _effects.AddLayerCommand.Execute(null);
        _effects.SaveShowCommand.Execute(null);
        Assert.Null(_ws.AutosaveName());
        int written = _autosaves;
        _time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(written, _autosaves);
        Assert.Null(_ws.AutosaveName());
    }

    [Fact]
    public async Task Every_change_is_autosaved_and_offered_again_at_the_next_start()
    {
        _effects.ShowName = "Party";
        _effects.AddLayerCommand.Execute(null);
        _effects.AddLayerCommand.Execute(null);
        int layers = _doc.Show.Scenes[0].Layers.Count;
        await Autosaved();
        Assert.Equal("Party", _ws.AutosaveName());
        Assert.Empty(_ws.ShowNames()); // the autosave is not a show

        // The app is gone without a save. Next start: no → the autosave is thrown away.
        var declined = new ShowDocument(_ws, _time, a => a());
        declined.OfferRestore();
        Assert.Contains("'Party'", declined.ConfirmText);
        var again = new ShowDocument(_ws, _time, a => a());
        again.OfferRestore();
        again.ConfirmCommand.Execute(null);
        Assert.Equal(("Party", true, layers), (again.Name, again.IsDirty, again.Show.Scenes[0].Layers.Count));
        again.Save();
        Assert.Null(_ws.AutosaveName());
        Assert.Equal(["Party"], _ws.ShowNames());

        declined.DismissCommand.Execute(null);
        Assert.Null(declined.ConfirmText);
        Assert.False(declined.IsDirty);
        var clean = new ShowDocument(_ws, _time, a => a());
        clean.OfferRestore();
        Assert.Null(clean.ConfirmText);

        _effects.AddLayerCommand.Execute(null);
        _effects.SaveShowCommand.Execute(null); // asks: "Party" is on disk now and was not saved from here
        _doc.ConfirmCommand.Execute(null);
        Assert.Null(_ws.AutosaveName()); // saved: nothing to restore
    }

    [Fact]
    public void Closing_the_window_with_unsaved_changes_asks_and_the_screen_is_locked_while_a_question_is_open()
    {
        var shell = new ShellViewModel([_effects, _timeline], new StartupInfo(), document: _doc);
        int closed = 0;
        Assert.True(shell.CanClose(() => closed++));
        Assert.True(shell.CanInteract);

        _effects.AddLayerCommand.Execute(null);
        Assert.False(shell.CanClose(() => closed++));
        Assert.Contains("Close anyway?", _doc.ConfirmText);
        Assert.False(shell.CanInteract);
        _doc.DismissCommand.Execute(null);
        Assert.Equal(0, closed);
        Assert.True(shell.CanInteract);

        Assert.False(shell.CanClose(() => closed++));
        _doc.ConfirmCommand.Execute(null);
        Assert.Equal(1, closed);
        Assert.True(shell.CanClose(() => closed++)); // the close that the yes started
    }

    [Fact]
    public void Both_screens_share_one_undo_history_which_another_show_clears()
    {
        _effects.AddLayerCommand.Execute(null);  // on the Effects screen
        _timeline.AddTrackCommand.Execute(null); // on the Timeline screen
        Assert.True(_effects.CanUndo && _timeline.CanUndo);
        var show = _doc.Show;

        _effects.UndoCommand.Execute(null);      // the track, made on the other screen
        Assert.Single(show.Timelines[0].Tracks);
        Assert.True(_effects.CanRedo && _timeline.CanRedo);
        _timeline.UndoCommand.Execute(null);     // the layer
        Assert.Single(show.Scenes[0].Layers);
        Assert.False(_effects.CanUndo || _timeline.CanUndo);
        _effects.Entered();                      // shows what the other screen brought back
        Assert.Single(_effects.Layers);

        _timeline.RedoCommand.Execute(null);
        _timeline.RedoCommand.Execute(null);
        Assert.Equal((2, 2), (show.Scenes[0].Layers.Count, show.Timelines[0].Tracks.Count));
        Assert.Equal(2, _timeline.Tracks.Count);
        Assert.Same(show, _doc.Show);            // the engine and both screens hold this object

        _doc.New();
        Assert.False(_effects.CanUndo || _effects.CanRedo || _timeline.CanUndo);
    }

    [Fact]
    public void An_operation_is_one_undo_step_whatever_happens_inside_it_and_fifty_are_kept()
    {
        var show = _doc.Show;
        _doc.Quiet(() => _doc.Operation(null, () => show.Palettes.Add(new Palette("Built", [])))); // a screen building its editors
        Assert.False(_doc.CanUndo || _doc.IsDirty);

        _doc.Operation(null, () =>
        {
            show.Palettes.Add(new Palette("A", [new Rgb(1, 0, 0)]));
            _doc.Operation(null, () => show.Palettes.Add(new Palette("B", [])));
        });
        Assert.True(_doc.IsDirty);
        Assert.True(_doc.Undo(a => a()));
        Assert.Equal(["Built"], show.Palettes.Select(p => p.Name));
        Assert.False(_doc.Undo(a => a()));
        Assert.True(_doc.Redo(a => a()));
        Assert.Equal(["Built", "A", "B"], show.Palettes.Select(p => p.Name));
        Assert.Equal(new Rgb(1, 0, 0), show.Palettes[1].Stops[0]);

        // Changes that join are one step: always, or only while they follow each other closely.
        _doc.Operation("drag", () => show.Palettes.RemoveAt(0));
        _time.Advance(TimeSpan.FromMinutes(1));
        _doc.Operation("drag", () => show.Palettes.RemoveAt(0));
        _doc.EndStep();
        _doc.Operation("drag", () => show.Palettes.RemoveAt(0));
        _doc.Undo(a => a());
        Assert.Equal(["B"], show.Palettes.Select(p => p.Name));
        _doc.Undo(a => a());
        Assert.Equal(3, show.Palettes.Count);

        // A change that fails is no step, and what was taken back can still be made again.
        _doc.Redo(a => a());
        _doc.Undo(a => a());
        Assert.Throws<InvalidOperationException>(() => _doc.Operation("drag", () => throw new InvalidOperationException()));
        Assert.True(_doc.CanRedo);
        Assert.True(_doc.Undo(a => a()));
        Assert.False(_doc.Undo(a => a()));

        for (int i = 0; i < 60; i++) _doc.Operation(null, () => show.Palettes.Add(new Palette($"P{i}", [])));
        int undone = 0;
        for (; _doc.Undo(a => a()); undone++) { }
        Assert.Equal(ShowDocument.UndoSteps, undone);
        Assert.Equal(50, undone);
    }

    [Fact]
    public void Undo_brings_back_the_designed_effects()
    {
        _doc.Operation(null, () => _doc.Show.Designs.Add(new() { Name = "A" }));
        Assert.True(_doc.Undo(a => a()));
        Assert.Empty(_doc.Show.Designs);
        Assert.True(_doc.Redo(a => a()));
        Assert.Equal("A", Assert.Single(_doc.Show.Designs).Name);
    }
}
