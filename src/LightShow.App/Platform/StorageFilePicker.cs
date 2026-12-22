using LightShow.Core;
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
        string name = Path.GetFileName(file.Name);
        // The name is the other app's word: one that is no plain file name ("", "..", "NUL.mp3") is not written.
        if (!Workspace.IsFileName(name)) throw new InvalidOperationException($"'{file.Name}' cannot be used as a file name here. Rename the file and pick it again.");
        await using var from = await file.OpenReadAsync();
        return await CopyMusicAsync(from, workspace.MusicFolder, name);
    }

    /// <summary>Copies picked music into <paramref name="folder"/> under a name that is free there ("song (2).mp3").
    /// The content is another app's: it is written to <c>&lt;copy&gt;.part</c> and only gets its name when all of it
    /// is there, so a copy that breaks off leaves no half song behind (a package would carry it, the analysis would
    /// fail on it).</summary>
    /// <param name="maxBytes">Most bytes it may have: as much as a package.</param>
    /// <returns>The path of the copy.</returns>
    /// <exception cref="InvalidDataException">It is longer than <paramref name="maxBytes"/>.</exception>
    internal static async Task<string> CopyMusicAsync(Stream from, string folder, string name, long maxBytes = 512L << 20)
    {
        // The name an import takes back (one short line of at most 128 characters, extension kept).
        string extension = Path.GetExtension(name);
        if (extension.Length > 32) extension = ""; // no real extension is that long; the whole name must stay within 128
        string stem = NetText.OneLine(Path.GetFileNameWithoutExtension(name), 128 - extension.Length).Trim() is { Length: > 0 } clean ? clean : "music";
        name = stem + extension;
        Directory.CreateDirectory(folder);
        string copy = Path.Combine(folder, name);
        for (int n = 2; File.Exists(copy); n++)
        {
            string suffix = $" ({n})";
            copy = Path.Combine(folder, NetText.OneLine(stem, 128 - extension.Length - suffix.Length) + suffix + extension);
        }
        string part = copy + ".part";
        try
        {
            await using (var to = File.Create(part))
            {
                var buffer = new byte[81920];
                long total = 0;
                for (int read; (read = await from.ReadAsync(buffer)) > 0; await to.WriteAsync(buffer.AsMemory(0, read)))
                    if ((total += read) > maxBytes) throw new InvalidDataException($"'{name}' is larger than {maxBytes >> 20} MB.");
            }
            File.Move(part, copy); // not over a file that took the name meanwhile
            return copy;
        }
        finally
        {
            try { File.Delete(part); } // gone already after the move
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover .part is no music: nothing reads it */ }
        }
    }
}
