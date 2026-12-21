using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace LightShow.App.Platform;

/// <summary><see cref="IFilePicker"/> through Avalonia's storage provider (desktop dialogs, Android's document picker).</summary>
public sealed class StorageFilePicker(Workspace workspace) : IFilePicker
{
    private static readonly FilePickerFileType Package = new("LightShow package") { Patterns = ["*.lightshow"], MimeTypes = ["application/zip", "application/octet-stream"] };

    /// <summary>What "Open music" offers: the same file types a package may carry.</summary>
    public static IReadOnlyList<string> MusicPatterns { get; } = [.. Pages.ProjectPackage.MusicExtensions.Select(e => "*" + e)];

    private static TopLevel? Top => Application.Current?.ApplicationLifetime switch
    {
        IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow,
        ISingleViewApplicationLifetime single => TopLevel.GetTopLevel(single.MainView),
        _ => null,
    };

    public async Task<Stream?> OpenPackageAsync()
    {
        if (Top is not { } top) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import package", FileTypeFilter = [Package] });
        return files is [var file] ? await file.OpenReadAsync() : null;
    }

    public async Task<Stream?> SavePackageAsync(string suggestedName)
    {
        if (Top is not { } top) return null;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export package", SuggestedFileName = suggestedName, DefaultExtension = "lightshow", FileTypeChoices = [Package],
        });
        return file == null ? null : await file.OpenWriteAsync();
    }

    public async Task<string?> PickMusicAsync()
    {
        if (Top is not { } top) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open music",
            FileTypeFilter = [new FilePickerFileType("Music") { Patterns = MusicPatterns, MimeTypes = ["audio/*", "video/mp4"] }],
        });
        if (files is not [var file]) return null;
        if (file.TryGetLocalPath() is { } path) return path;

        // Android hands out content without a path, and only for now: keep a copy in the workspace.
        // ponytail: every pick makes a new copy (never over a file that may be loaded or playing); picking the same
        // song again leaves the old copy behind. Name the copy by content hash if that piles up.
        Directory.CreateDirectory(workspace.MusicFolder);
        string name = Path.GetFileName(file.Name);
        // The name is the other app's word: one that is no plain file name ("", "..", "NUL.mp3") is not written.
        if (!Workspace.IsFileName(name)) throw new InvalidOperationException($"'{file.Name}' cannot be used as a file name here. Rename the file and pick it again.");
        string copy = Path.Combine(workspace.MusicFolder, name);
        for (int n = 2; File.Exists(copy); n++)
            copy = Path.Combine(workspace.MusicFolder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
        await using var from = await file.OpenReadAsync();
        await using var to = File.Create(copy);
        await from.CopyToAsync(to);
        return copy;
    }
}
