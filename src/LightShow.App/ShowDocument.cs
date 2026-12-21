using LightShow.Effects;

namespace LightShow.App;

/// <summary>The show that is open: the one object the Effects and the Timeline screen both edit, so what is made on
/// one is there on the other without saving. Opening or starting another show replaces it and raises
/// <see cref="Changed"/>; edits inside the show raise nothing (a screen reads the show again when it is entered).</summary>
public sealed class ShowDocument(Workspace workspace)
{
    public Show Show { get; private set; } = new();
    /// <summary>The name the show is saved under.</summary>
    public string Name { get; set; } = "Show 1";
    /// <summary>Another show became the open one.</summary>
    public event Action? Changed;

    /// <summary>Names of the saved shows, sorted.</summary>
    public IReadOnlyList<string> SavedNames() => workspace.ShowNames();

    /// <summary>Starts an empty show. What was not saved of the one before is gone.</summary>
    public void New() => Set(new Show(), "Show 1");

    /// <exception cref="InvalidDataException">The file is not a show this release can read.</exception>
    public void Open(string name) => Set(workspace.LoadShow(name), name);

    public void Save() => workspace.SaveShow(Name.Trim(), Show);

    private void Set(Show show, string name)
    {
        (Show, Name) = (show, name);
        Changed?.Invoke();
    }
}
