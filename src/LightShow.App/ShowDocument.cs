using LightShow.Core;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>The show that is open: the one object the two parts of the Show screen both edit, so what is made on
/// one is there on the other without saving. Opening or starting another show replaces it and raises
/// <see cref="Changed"/>; edits inside the show raise nothing (a screen reads the show again when it is entered), but
/// the screen that made one calls <see cref="Touch"/>: the show is then <see cref="IsDirty"/> and, within
/// <see cref="AutosaveDelay"/>, written to the workspace's autosave file, from which <see cref="OfferRestore"/>
/// brings it back after a crash. Used on the UI thread only.
/// <para>Also holds the one question the shell shows above every screen (<see cref="ConfirmText"/>): discard unsaved
/// changes, overwrite another show, restore the autosave.</para></summary>
/// <param name="post">Runs an action on the UI thread (the autosave timer's tick); tests pass a direct call.</param>
public sealed partial class ShowDocument(Workspace workspace, TimeProvider? time = null, Action<Action>? post = null) : ObservableObject
{
    /// <summary>How long after a change the autosave is written at the latest; changes in between go into the same write.</summary>
    public static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<Action> _post = post ?? (a => Dispatcher.UIThread.Post(a));
    private readonly Lock _io = new(); // one autosave file operation at a time
    private long _snapshots;           // counts copies taken
    private long _written;             // (under _io) the newest copy written, or the count when the autosave was last deleted: older copies are stale
    private ITimer? _timer;
    private bool _pending;             // changed since the last copy was taken
    private string _name = "Show 1";
    private string? _savedAs; // the file the show was opened from or last saved to
    private Func<Task>? _yes;
    private Action? _no;

    public Show Show { get; private set; } = new();
    /// <summary>The name the show is saved under.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            if (IsDirty) Schedule(); // the autosave carries the name
        }
    }

    /// <summary>The autosave file was written (after a change, on a pool thread) or could not be: for tests.</summary>
    public event Action? Autosaved;
    /// <summary>Another show became the open one.</summary>
    public event Action? Changed;

    /// <summary>The show was edited since it was opened or saved.</summary>
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    /// <summary>A question waiting for <see cref="ConfirmCommand"/> (yes) or <see cref="DismissCommand"/> (no), else null.</summary>
    [ObservableProperty] public partial string? ConfirmText { get; private set; }

    /// <summary>Names of the saved shows, sorted.</summary>
    public IReadOnlyList<string> SavedNames() => workspace.ShowNames();

    /// <summary>The show was edited: it is dirty, and its autosave is due. Costs nothing per call: a drag that
    /// changes the show sixty times a second gives one write a second. Never throws.</summary>
    public void Touch()
    {
        IsDirty = true;
        Schedule();
    }

    /// <summary>The autosave that was started last; done when its file is written. For what must not touch the
    /// workspace folder meanwhile (tests that delete it).</summary>
    public Task Writing { get; private set; } = Task.CompletedTask;

    private void Schedule()
    {
        _pending = true;
        _timer ??= _time.CreateTimer(_ =>
        {
            try
            {
                // The copy is taken on the UI thread, where nothing changes the show meanwhile; the file is
                // written off it.
                _post(() =>
                {
                    if (Snapshot() is { } copy) Writing = Task.Run(() => Write(copy));
                });
            }
            catch (Exception) { /* no UI thread to post to (the app is going down): Flush on the close path has it */ }
        }, null, AutosaveDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Writes an autosave that is still due, now and on this thread: before the app closes, and before a
    /// question that may end in throwing the show away.</summary>
    public void Flush()
    {
        if (Snapshot() is { } copy) Write(copy);
    }

    private (long Number, string Name, string Json)? Snapshot()
    {
        _timer?.Dispose();
        _timer = null;
        if (!_pending) return null;
        _pending = false;
        try { return (++_snapshots, Name, ShowStore.ToJson(Show)); }
        catch (Exception) { return null; } // best effort: an edit must not fail because its safety copy could not be made
    }

    private void Write((long Number, string Name, string Json) copy)
    {
        lock (_io)
        {
            if (copy.Number <= _written) return; // a newer one is there, or the show was saved or replaced meanwhile
            _written = copy.Number;
            try { workspace.SaveAutosave(copy.Name, copy.Json); }
            catch (Exception) { /* best effort */ }
        }
        Autosaved?.Invoke();
    }

    /// <summary>The show is saved or gone: no autosave is due, none that is on its way is written, the file is deleted.</summary>
    private void DropAutosave()
    {
        _timer?.Dispose();
        _timer = null;
        _pending = false;
        lock (_io)
        {
            _written = _snapshots;
            workspace.DeleteAutosave();
        }
    }

    /// <summary>Starts an empty show. What was not saved of the one before is gone.</summary>
    public void New() => Set(new Show(), "Show 1", null);

    /// <exception cref="InvalidDataException">The file is not a show this release can read.</exception>
    public void Open(string name) => Set(workspace.LoadShow(name), name, name);

    /// <summary>The name as a file gets it: one line of at most 64 characters (what a package takes back), trimmed;
    /// "Show N" (the first not saved yet) if nothing is left.</summary>
    private string CleanName()
    {
        if (NetText.OneLine(Name, 64).Trim() is { Length: > 0 } name) return name;
        int n = 1;
        while (SavedNames().Contains($"Show {n}", StringComparer.OrdinalIgnoreCase)) n++;
        return $"Show {n}";
    }

    public void Save()
    {
        _name = CleanName(); // the name the file gets, which an import takes back: one short line
        workspace.SaveShow(Name, Show);
        _savedAs = Name;
        IsDirty = false;
        DropAutosave();
    }

    private void Set(Show show, string name, string? savedAs)
    {
        (Show, _name, _savedAs) = (show, name, savedAs);
        ForgetUndo();
        IsDirty = false;
        DropAutosave();
        Changed?.Invoke();
    }

    /// <summary>Runs <paramref name="go"/> (which replaces the show) at once, or only after a yes if the show has
    /// unsaved changes.</summary>
    /// <param name="what">The end of the question, e.g. "Start a new show anyway?".</param>
    public Task Discarding(string what, Func<Task> go)
    {
        if (!IsDirty) return go();
        Flush(); // while the question is open (and if the app dies over it) the autosave is complete
        return Ask($"'{Name}' has changes that are not saved. {what}", go);
    }

    /// <summary>Runs <paramref name="save"/> at once, or only after a yes if it would replace a saved show that is
    /// not the one this show was opened from or last saved to.</summary>
    public Task Overwriting(Func<Task> save)
    {
        string name = CleanName();
        bool other = !string.Equals(name, _savedAs, StringComparison.OrdinalIgnoreCase) && SavedNames().Contains(name, StringComparer.OrdinalIgnoreCase);
        return other ? Ask($"A show named '{name}' is already saved. Replace it with this one?", save) : save();
    }

    /// <summary>Shows a question; a question that was still open is dropped unanswered.</summary>
    /// <returns>Completed: the answer comes through the commands.</returns>
    public Task Ask(string question, Func<Task> yes, Action? no = null)
    {
        (ConfirmText, _yes, _no) = (question, yes, no);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task Confirm()
    {
        var yes = _yes;
        (ConfirmText, _yes, _no) = (null, null, null);
        return yes?.Invoke() ?? Task.CompletedTask;
    }

    [RelayCommand]
    private void Dismiss()
    {
        var no = _no;
        (ConfirmText, _yes, _no) = (null, null, null);
        no?.Invoke();
    }

    /// <summary>At the start of the app: if the last session ended with unsaved changes, asks whether to bring them
    /// back. No throws the autosave away.</summary>
    public void OfferRestore()
    {
        if (IsDirty || workspace.AutosaveName() is not { } name) return;
        Ask($"Changes to '{name}' were not saved when LightShow was last closed. Restore them?", () =>
        {
            try
            {
                var show = workspace.LoadAutosave();
                (Show, _name, _savedAs) = (show, name, null); // saving over a show of that name asks first
                ForgetUndo();
                IsDirty = true;
                Changed?.Invoke();
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { workspace.DeleteAutosave(); }
            return Task.CompletedTask;
        }, DropAutosave);
    }

    // ----- undo -----

    /// <summary>How many changes can be taken back.</summary>
    public const int UndoSteps = 50;
    /// <summary>Changes of the same value no further apart than this are one undo step (a slider drag, a turn of the wheel).</summary>
    public static readonly TimeSpan SameEdit = TimeSpan.FromSeconds(0.5);

    private readonly List<string> _undo = [], _redo = []; // the show as JSON, newest last
    private object? _lastStep; // what the newest undo step was taken for: more of the same joins it
    private long _lastAt;      // when that was changed last
    private int _depth;        // > 0 inside an operation: it is one undo step

    /// <summary>There is a change to take back. One history for the open show, whichever screen made the change.</summary>
    [ObservableProperty] public partial bool CanUndo { get; private set; }
    [ObservableProperty] public partial bool CanRedo { get; private set; }

    // ponytail: a step is the whole show as JSON; store differences if shows get big.
    private string Capture() => System.Text.Json.JsonSerializer.Serialize(Show, Json);
    private static System.Text.Json.JsonSerializerOptions Json
    {
        get
        {
            EffectRegistry.EnsureRegistered();
            return EffectJson.Options;
        }
    }

    /// <summary>Runs a change to the show as one undo step and marks the show as edited (<see cref="Touch"/>).
    /// Changes made inside it belong to the step. A step with the same <paramref name="joins"/> as the one before
    /// joins that one (a drag, a slider): always, or with <paramref name="within"/> only if the last change of it
    /// was no longer ago than that.</summary>
    public void Operation(object? joins, Action change, TimeSpan? within = null)
    {
        string? before = null; // the show before a step of its own
        if (_depth == 0)
        {
            long now = _time.GetTimestamp();
            if (joins == null || !Equals(joins, _lastStep) || _time.GetElapsedTime(_lastAt, now) > within) before = Capture();
            (_lastStep, _lastAt) = (joins, now);
        }
        _depth++;
        try { change(); }
        catch
        {
            if (_depth == 1) _lastStep = null; // a change that failed is no step, and nothing joins it
            throw;
        }
        finally { _depth--; }
        if (_depth > 0) return;
        if (before != null)
        {
            _undo.Add(before);
            if (_undo.Count > UndoSteps) _undo.RemoveAt(0);
            _redo.Clear();
            (CanUndo, CanRedo) = (true, false);
        }
        Touch();
    }

    /// <summary>Runs something whose changes to the show are no undo steps and no edits: a screen building its
    /// editors, or showing what undo brought back.</summary>
    public void Quiet(Action build)
    {
        _depth++;
        try { build(); }
        finally { _depth--; }
    }

    /// <summary>The next change is a step of its own, whatever it joins.</summary>
    public void EndStep() => _lastStep = null;

    private void ForgetUndo()
    {
        _undo.Clear();
        _redo.Clear();
        _lastStep = null;
        CanUndo = CanRedo = false;
    }

    /// <summary>Takes back the last change (up to <see cref="UndoSteps"/>): the show's scenes, timelines, groups, designed effects and
    /// palettes are as they were before it, in the same <see cref="Show"/> object (it is what the screens and the
    /// engine hold) but as new objects. The screen that asked shows them again.</summary>
    /// <param name="edit">Runs the replacement while no frame is rendered.</param>
    /// <returns>False if there was nothing to take back.</returns>
    public bool Undo(Action<Action> edit) => Step(_undo, _redo, edit);

    /// <summary>Makes the change again that <see cref="Undo"/> took back last.</summary>
    public bool Redo(Action<Action> edit) => Step(_redo, _undo, edit);

    private bool Step(List<string> from, List<string> to, Action<Action> edit)
    {
        if (from.Count == 0) return false;
        to.Add(Capture());
        var state = System.Text.Json.JsonSerializer.Deserialize<Show>(from[^1], Json)!;
        from.RemoveAt(from.Count - 1);
        edit(() =>
        {
            Replace(Show.Palettes, state.Palettes);
            Replace(Show.Groups, state.Groups);
            Replace(Show.Designs, state.Designs);
            Replace(Show.Scenes, state.Scenes);
            Replace(Show.Timelines, state.Timelines);
        });
        _lastStep = null;
        (CanUndo, CanRedo) = (_undo.Count > 0, _redo.Count > 0);
        Touch();
        return true;

        static void Replace<T>(List<T> list, List<T> with)
        {
            list.Clear();
            list.AddRange(with);
        }
    }
}
