using LightShow.App.Pages;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class ShowDocumentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-doc-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly ShowDocument _doc;
    private readonly EffectTestViewModel _effects;
    private readonly TimelineViewModel _timeline;

    public ShowDocumentTests()
    {
        _ws = Workspace.Open(_root);
        _doc = new ShowDocument(_ws);
        var engine = new OutputEngine(new DeviceSession((_, _) => new VirtualDevice("dev", 8)), post: a => a());
        _effects = new EffectTestViewModel(_ws, new AppSettings(), engine, post: a => a(), document: _doc);
        _timeline = new TimelineViewModel(_ws, new AppSettings(), engine, post: a => a(), document: _doc);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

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

        await _timeline.NewShowCommand.ExecuteAsync(null);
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

    [Fact]
    public void Every_change_is_autosaved_and_offered_again_at_the_next_start()
    {
        _effects.ShowName = "Party";
        _effects.AddLayerCommand.Execute(null);
        _effects.AddLayerCommand.Execute(null);
        int layers = _doc.Show.Scenes[0].Layers.Count;
        Assert.Equal("Party", _ws.AutosaveName());
        Assert.Empty(_ws.ShowNames()); // the autosave is not a show

        // The app is gone without a save. Next start: no → the autosave is thrown away.
        var declined = new ShowDocument(_ws);
        declined.OfferRestore();
        Assert.Contains("'Party'", declined.ConfirmText);
        var again = new ShowDocument(_ws);
        again.OfferRestore();
        again.ConfirmCommand.Execute(null);
        Assert.Equal(("Party", true, layers), (again.Name, again.IsDirty, again.Show.Scenes[0].Layers.Count));
        again.Save();
        Assert.Null(_ws.AutosaveName());
        Assert.Equal(["Party"], _ws.ShowNames());

        declined.DismissCommand.Execute(null);
        Assert.Null(declined.ConfirmText);
        Assert.False(declined.IsDirty);
        var clean = new ShowDocument(_ws);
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
}
