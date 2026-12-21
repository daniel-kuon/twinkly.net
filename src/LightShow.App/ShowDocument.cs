using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>The show that is open: the one object the Effects and the Timeline screen both edit, so what is made on
/// one is there on the other without saving. Opening or starting another show replaces it and raises
/// <see cref="Changed"/>; edits inside the show raise nothing (a screen reads the show again when it is entered), but
/// the screen that made one calls <see cref="Touch"/>: the show is then <see cref="IsDirty"/> and written to the
/// workspace's autosave file, from which <see cref="OfferRestore"/> brings it back after a crash.
/// <para>Also holds the one question the shell shows above every screen (<see cref="ConfirmText"/>): discard unsaved
/// changes, overwrite another show, restore the autosave.</para></summary>
public sealed partial class ShowDocument(Workspace workspace) : ObservableObject
{
    private string? _savedAs; // the file the show was opened from or last saved to
    private Func<Task>? _yes;
    private Action? _no;

    public Show Show { get; private set; } = new();
    /// <summary>The name the show is saved under.</summary>
    public string Name { get; set; } = "Show 1";
    /// <summary>Another show became the open one.</summary>
    public event Action? Changed;

    /// <summary>The show was edited since it was opened or saved.</summary>
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    /// <summary>A question waiting for <see cref="ConfirmCommand"/> (yes) or <see cref="DismissCommand"/> (no), else null.</summary>
    [ObservableProperty] public partial string? ConfirmText { get; private set; }

    /// <summary>Names of the saved shows, sorted.</summary>
    public IReadOnlyList<string> SavedNames() => workspace.ShowNames();

    /// <summary>The show was edited: it is dirty, and saved to the autosave file. Never throws.</summary>
    // ponytail: the whole show is written on every change (a few ms); write it on a timer if shows get big.
    public void Touch()
    {
        IsDirty = true;
        try { workspace.SaveAutosave(Name, Show); }
        catch (Exception) { /* best effort: an edit must not fail because its safety copy could not be written */ }
    }

    /// <summary>Starts an empty show. What was not saved of the one before is gone.</summary>
    public void New() => Set(new Show(), "Show 1", null);

    /// <exception cref="InvalidDataException">The file is not a show this release can read.</exception>
    public void Open(string name) => Set(workspace.LoadShow(name), name, name);

    public void Save()
    {
        workspace.SaveShow(Name.Trim(), Show);
        _savedAs = Name.Trim();
        IsDirty = false;
        workspace.DeleteAutosave();
    }

    private void Set(Show show, string name, string? savedAs)
    {
        (Show, Name, _savedAs) = (show, name, savedAs);
        IsDirty = false;
        workspace.DeleteAutosave();
        Changed?.Invoke();
    }

    /// <summary>Runs <paramref name="go"/> (which replaces the show) at once, or only after a yes if the show has
    /// unsaved changes.</summary>
    /// <param name="what">The end of the question, e.g. "Start a new show anyway?".</param>
    public Task Discarding(string what, Func<Task> go) =>
        IsDirty ? Ask($"'{Name}' has changes that are not saved. {what}", go) : go();

    /// <summary>Runs <paramref name="save"/> at once, or only after a yes if it would replace a saved show that is
    /// not the one this show was opened from or last saved to.</summary>
    public Task Overwriting(Func<Task> save)
    {
        string name = Name.Trim();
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
                (Show, Name, _savedAs) = (show, name, null); // saving over a show of that name asks first
                IsDirty = true;
                Changed?.Invoke();
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { workspace.DeleteAutosave(); }
            return Task.CompletedTask;
        }, workspace.DeleteAutosave);
    }
}
