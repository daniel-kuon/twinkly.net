using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace LightShow.App.Platform;

/// <summary><see cref="IFilePicker"/> through Avalonia's storage provider (desktop dialogs, Android's document picker).</summary>
public sealed class StorageFilePicker(Workspace workspace) : IFilePicker
{
    public async Task<string?> PickMusicAsync()
    {
        var top = Application.Current?.ApplicationLifetime switch
        {
            IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow,
            ISingleViewApplicationLifetime single => TopLevel.GetTopLevel(single.MainView),
            _ => null,
        };
        if (top == null) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open music",
            FileTypeFilter = [new FilePickerFileType("Music") { Patterns = ["*.mp3", "*.wav", "*.flac", "*.ogg"], MimeTypes = ["audio/*"] }],
        });
        if (files is not [var file]) return null;
        if (file.TryGetLocalPath() is { } path) return path;

        // Android hands out content without a path, and only for now: keep a copy in the workspace.
        string copy = Path.Combine(workspace.MusicFolder, Path.GetFileName(file.Name));
        await using var from = await file.OpenReadAsync();
        await using var to = File.Create(copy);
        await from.CopyToAsync(to);
        return copy;
    }
}
