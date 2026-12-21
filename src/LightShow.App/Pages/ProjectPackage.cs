using System.IO.Compression;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>Moves a project between devices as one <c>.lightshow</c> file: a zip with <c>installations/&lt;id&gt;.json</c>,
/// <c>shows/&lt;name&gt;.show.json</c>, <c>music/&lt;hash&gt;.analysis.json</c> and, if wanted, the music files as
/// <c>music/&lt;file&gt;</c>.</summary>
public static class ProjectPackage
{
    public const string Extension = ".lightshow";
    private const string Installations = "installations", Shows = "shows", Music = "music";
    private const string Json = ".json", ShowSuffix = ".show.json", AnalysisSuffix = ".analysis.json";
    private const long MaxBytes = 2L << 30;

    /// <summary>Writes the package to <paramref name="to"/> (left open).</summary>
    /// <param name="includeMusic">Also the music files in the workspace's music folder and the ones the chosen shows' timelines play.</param>
    public static void Export(Workspace ws, IEnumerable<string> installationIds, IEnumerable<string> showNames, bool includeMusic, Stream to)
    {
        using var zip = new ZipArchive(to, ZipArchiveMode.Create, leaveOpen: true);
        var music = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // file name → path
        foreach (string id in installationIds)
            zip.CreateEntryFromFile(Path.Combine(ws.InstallationsFolder, id + Json), $"{Installations}/{id}{Json}");
        foreach (string name in showNames)
        {
            zip.CreateEntryFromFile(Path.Combine(ws.ShowsFolder, name + ShowSuffix), $"{Shows}/{name}{ShowSuffix}");
            if (!includeMusic) continue;
            foreach (var t in ws.LoadShow(name).Timelines)
                if (t.MusicPath is { } path && File.Exists(path)) music.TryAdd(FileNameOf(path), path);
        }
        foreach (string file in Directory.EnumerateFiles(ws.MusicFolder))
            if (file.EndsWith(AnalysisSuffix, StringComparison.OrdinalIgnoreCase)) zip.CreateEntryFromFile(file, $"{Music}/{Path.GetFileName(file)}");
            else if (includeMusic) music[Path.GetFileName(file)] = file;
        foreach (var (name, path) in music) zip.CreateEntryFromFile(path, $"{Music}/{name}");
    }

    /// <summary>Adds what the package holds to the workspace. Nothing that is there is overwritten: an installation, show
    /// or music file whose name is taken by something different comes in under a new name ("name (2)"); one that is
    /// already there unchanged is left alone. Devices of imported installations are added to the device list.</summary>
    /// <returns>One line per thing imported or left alone, for the user.</returns>
    /// <exception cref="InvalidDataException">Not a package, a file in it is damaged or from a newer release, or it holds a
    /// file that does not belong in a package (e.g. one that would be written outside the workspace). Nothing was imported.</exception>
    public static IReadOnlyList<string> Import(Workspace ws, Stream from)
    {
        string temp = Path.Combine(ws.Root, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipArchive zip;
            try { zip = new ZipArchive(from, ZipArchiveMode.Read, leaveOpen: true); }
            catch (InvalidDataException e) { throw new InvalidDataException($"This is not a LightShow package: {e.Message}", e); }
            using var closing = zip;

            // Every name is checked before anything is written, and no name from the package is used on the way:
            // the entries are unpacked as 0, 1, 2, …
            var files = new List<(string Folder, string Name, string Path)>();
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue; // a folder: nothing to write
                string[] parts = entry.FullName.Split('/');
                // The part before the suffix becomes a file name of its own (the id, the show's name).
                bool belongs = parts.Length == 2 && IsPlainFileName(parts[1]) && parts[0] switch
                {
                    Installations => Ends(parts[1], Json) && IsPlainFileName(parts[1][..^Json.Length]),
                    Shows => Ends(parts[1], ShowSuffix) && IsPlainFileName(parts[1][..^ShowSuffix.Length]),
                    Music => true,
                    _ => false,
                };
                if (!belongs)
                    throw new InvalidDataException($"The package contains '{entry.FullName}', which does not belong in a LightShow package. Nothing was imported.");
                // ponytail: trusts the sizes the zip declares; count the bytes while copying if packages from strangers matter.
                if ((total += entry.Length) > MaxBytes)
                    throw new InvalidDataException("The package unpacks to more than 2 GB. Nothing was imported.");
                files.Add((parts[0], parts[1], Path.Combine(temp, files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }

            Directory.CreateDirectory(temp);
            for (int i = 0, f = 0; i < zip.Entries.Count; i++)
                if (!zip.Entries[i].FullName.EndsWith('/')) zip.Entries[i].ExtractToFile(files[f++].Path);

            // Everything is read (and so validated) by its store before the workspace is touched.
            var installations = new List<(string Id, Installation Inst, string Path)>();
            var shows = new List<(string Name, Show Show, string Path)>();
            try
            {
                foreach (var (folder, name, path) in files)
                    if (folder == Installations) installations.Add((name[..^Json.Length], InstallationStore.Load(path), path));
                    else if (folder == Shows) shows.Add((name[..^ShowSuffix.Length], ShowStore.Load(path), path));
                    else if (Ends(name, AnalysisSuffix)) MusicAnalysisStore.Load(path);
            }
            catch (InvalidDataException e)
            {
                throw new InvalidDataException($"{e.Message.Replace(temp + Path.DirectorySeparatorChar, "package file ")} Nothing was imported.", e);
            }

            var report = new List<string>();
            var musicPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // name in the package → where it is now
            foreach (var (_, name, path) in files.Where(f => f.Folder == Music))
            {
                string target = Path.Combine(ws.MusicFolder, name);
                bool analysis = Ends(name, AnalysisSuffix);
                // An analysis is named by the hash of its song: one that is there is as good.
                if (File.Exists(target) && !analysis && !SameContent(target, path))
                    target = Path.Combine(ws.MusicFolder, Unique(Path.GetFileNameWithoutExtension(name),
                        n => File.Exists(Path.Combine(ws.MusicFolder, n + Path.GetExtension(name)))) + Path.GetExtension(name));
                if (!File.Exists(target)) File.Move(path, target);
                if (analysis) continue;
                musicPaths[name] = target;
                report.Add($"Music '{Path.GetFileName(target)}'.");
            }

            var registry = ws.LoadRegistry();
            bool newDevices = false;
            foreach (var (id, inst, path) in installations)
            {
                string target = Path.Combine(ws.InstallationsFolder, id + Json);
                if (File.Exists(target) && SameContent(target, path))
                {
                    report.Add($"Installation '{inst.Name}' is already here.");
                    continue;
                }
                string newId = File.Exists(target) ? Unique(id, n => File.Exists(Path.Combine(ws.InstallationsFolder, n + Json))) : id;
                if (newId != id) inst.Name = Unique(inst.Name, n => InstallationChoice.Load(ws).Any(c => c.Name == n));
                ws.SaveInstallation(newId, inst);
                report.Add(newId == id ? $"Installation '{inst.Name}'." : $"Installation '{inst.Name}' (another version of it is here already; both are kept).");
                foreach (var device in inst.Devices.Where(d => registry.Find(d.Id) == null))
                {
                    registry.AddOrUpdate(device);
                    newDevices = true;
                }
            }
            if (newDevices) ws.SaveRegistry(registry);

            foreach (var (name, show, path) in shows)
            {
                string target = Path.Combine(ws.ShowsFolder, name + ShowSuffix);
                if (File.Exists(target) && SameContent(target, path))
                {
                    report.Add($"Show '{name}' is already here.");
                    continue;
                }
                foreach (var t in show.Timelines) // the music came along: play it from where it is now
                    if (t.MusicPath is { } music && musicPaths.TryGetValue(FileNameOf(music), out string? here)) t.MusicPath = here;
                string newName = File.Exists(target) ? Unique(name, n => File.Exists(Path.Combine(ws.ShowsFolder, n + ShowSuffix))) : name;
                ws.SaveShow(newName, show);
                report.Add(newName == name ? $"Show '{name}'." : $"Show '{name}' as '{newName}' (another show of that name is here already).");
            }
            if (report.Count == 0) report.Add("The package is empty.");
            return report;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Ends(string name, string suffix) => name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name that stays inside its folder on every platform, whatever platform the package was made on.</summary>
    private static bool IsPlainFileName(string name) =>
        name.Trim('.', ' ').Length > 0 && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>The file name of a path written on any platform.</summary>
    private static string FileNameOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string Unique(string name, Func<string, bool> taken)
    {
        for (int n = 2; ; n++)
            if (!taken($"{name} ({n})")) return $"{name} ({n})";
    }

    private static bool SameContent(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
}
