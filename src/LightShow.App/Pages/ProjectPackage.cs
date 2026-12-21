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
    private const int MaxEntries = 2000;
    private static readonly string[] MusicExtensions = [".mp3", ".wav", ".ogg", ".flac"];

    /// <summary>Writes the package to <paramref name="to"/> (left open).</summary>
    /// <param name="includeMusic">Also the music files in the workspace's music folder. A path written in a show is never
    /// followed: a show that came from somewhere else could name any file of this computer, which would then leave it
    /// inside the package.</param>
    public static void Export(Workspace ws, IEnumerable<string> installationIds, IEnumerable<string> showNames, bool includeMusic, Stream to)
    {
        using var zip = new ZipArchive(to, ZipArchiveMode.Create, leaveOpen: true);
        foreach (string id in installationIds)
            zip.CreateEntryFromFile(Path.Combine(ws.InstallationsFolder, id + Json), $"{Installations}/{id}{Json}");
        foreach (string name in showNames)
            zip.CreateEntryFromFile(Path.Combine(ws.ShowsFolder, name + ShowSuffix), $"{Shows}/{name}{ShowSuffix}");
        foreach (string file in Directory.EnumerateFiles(ws.MusicFolder))
            if (file.EndsWith(AnalysisSuffix, StringComparison.OrdinalIgnoreCase) || includeMusic && IsMusic(file))
                zip.CreateEntryFromFile(file, $"{Music}/{Path.GetFileName(file)}");
    }

    /// <summary>Adds what the package holds to the workspace. Nothing that is there is overwritten: an installation, show
    /// or music file whose name is taken by something different comes in under a new name ("name (2)"); one that is
    /// already there unchanged is left alone. If writing fails half-way, what was written is removed again.
    /// <para>A show's music path is not trusted (it could name a network share, which Windows would log in to, or any
    /// local file): it is kept only if that music file came in the package, and then points to the imported copy.</para></summary>
    /// <param name="addDevices">Put the devices of the imported installations into the device list, if they are not in
    /// it. Their addresses come from the package; the report names them either way.</param>
    /// <param name="maxBytes">Most bytes the package may unpack to; counted while unpacking, not as the zip declares.</param>
    /// <param name="maxEntryBytes">Most bytes one file of the package may unpack to.</param>
    /// <returns>One line per thing imported or left alone, for the user.</returns>
    /// <exception cref="InvalidDataException">Not a package, too big, a file in it is damaged or from a newer release, or
    /// it holds a file that does not belong in a package (e.g. one that would be written outside the workspace).
    /// Nothing was imported.</exception>
    public static IReadOnlyList<string> Import(Workspace ws, Stream from, bool addDevices = false,
        long maxBytes = 512L << 20, long maxEntryBytes = 256L << 20)
    {
        string temp = Path.Combine(ws.Root, ".import-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (from.CanSeek && from.Length > maxBytes) throw TooBig(maxBytes);
            ZipArchive zip;
            try { zip = new ZipArchive(from, ZipArchiveMode.Read, leaveOpen: true); }
            catch (InvalidDataException e) { throw new InvalidDataException($"This is not a LightShow package: {e.Message}", e); }
            using var closing = zip;

            // Every name is checked before anything is written, and no name from the package is used on the way:
            // the entries are unpacked as 0, 1, 2, …
            var entries = zip.Entries.Where(e => !e.FullName.EndsWith('/')).ToList(); // a folder: nothing to write
            if (entries.Count > MaxEntries)
                throw new InvalidDataException($"The package holds {entries.Count} files; a LightShow package has at most {MaxEntries}. Nothing was imported.");
            var files = new List<(string Folder, string Name, string Path)>();
            foreach (var entry in entries)
            {
                string[] parts = entry.FullName.Split('/');
                // The part before the suffix becomes a file name of its own (the id, the show's name).
                bool belongs = parts.Length == 2 && IsPlainFileName(parts[1]) && parts[0] switch
                {
                    Installations => Ends(parts[1], Json) && IsPlainFileName(parts[1][..^Json.Length]),
                    Shows => Ends(parts[1], ShowSuffix) && IsPlainFileName(parts[1][..^ShowSuffix.Length]),
                    Music => Ends(parts[1], AnalysisSuffix) || IsMusic(parts[1]),
                    _ => false,
                };
                if (!belongs)
                    throw new InvalidDataException($"The package contains '{entry.FullName}', which does not belong in a LightShow package. Nothing was imported.");
                files.Add((parts[0], parts[1], Path.Combine(temp, files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }

            // Unpacked by hand to count the bytes that really come out: the sizes a zip declares can lie.
            Directory.CreateDirectory(temp);
            long total = 0;
            var buffer = new byte[81920];
            for (int i = 0; i < entries.Count; i++)
            {
                using var source = entries[i].Open();
                using var target = File.Create(files[i].Path);
                long size = 0;
                for (int read; (read = source.Read(buffer)) > 0; target.Write(buffer, 0, read))
                {
                    if ((size += read) > maxEntryBytes)
                        throw new InvalidDataException($"'{entries[i].FullName}' in the package unpacks to more than {maxEntryBytes >> 20} MB. Nothing was imported.");
                    if ((total += read) > maxBytes) throw TooBig(maxBytes);
                }
            }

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

            // From here on the workspace changes. Only new files are made (nothing is overwritten), so removing them
            // again puts it back exactly. The device list is one file, saved last: if that fails, it is unchanged.
            var written = new List<string>();
            try
            {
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
                    if (!File.Exists(target))
                    {
                        written.Add(target);
                        File.Move(path, target);
                    }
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
                    written.Add(Path.Combine(ws.InstallationsFolder, newId + Json));
                    ws.SaveInstallation(newId, inst);
                    report.Add(newId == id ? $"Installation '{inst.Name}'." : $"Installation '{inst.Name}' (another version of it is here already; both are kept).");
                    foreach (var device in inst.Devices.Where(d => registry.Find(d.Id) == null))
                    {
                        // The address is the package's word: say it, so a wrong one does not go unseen.
                        report.Add($"  Its device '{device.Name}' is expected at {device.Address}" +
                                   (addDevices ? " and was added to the device list." : "; it is not in the device list."));
                        if (!addDevices) continue;
                        registry.AddOrUpdate(device);
                        newDevices = true;
                    }
                }

                foreach (var (name, show, path) in shows)
                {
                    string target = Path.Combine(ws.ShowsFolder, name + ShowSuffix);
                    if (File.Exists(target) && SameContent(target, path))
                    {
                        report.Add($"Show '{name}' is already here.");
                        continue;
                    }
                    bool musicMissing = false;
                    foreach (var t in show.Timelines.Where(t => t.MusicPath != null))
                    {
                        // Only music that came along is played, from where it is now. Any other path is dropped.
                        t.MusicPath = musicPaths.GetValueOrDefault(FileNameOf(t.MusicPath!));
                        musicMissing |= t.MusicPath == null;
                    }
                    string newName = File.Exists(target) ? Unique(name, n => File.Exists(Path.Combine(ws.ShowsFolder, n + ShowSuffix))) : name;
                    written.Add(Path.Combine(ws.ShowsFolder, newName + ShowSuffix));
                    ws.SaveShow(newName, show);
                    report.Add(newName == name ? $"Show '{name}'." : $"Show '{name}' as '{newName}' (another show of that name is here already).");
                    if (musicMissing) report.Add($"  The music of '{newName}' is not in the package: pick it again on the Timeline screen.");
                }
                if (newDevices) ws.SaveRegistry(registry);
                if (report.Count == 0) report.Add("The package is empty.");
                return report;
            }
            catch
            {
                foreach (string file in written)
                    try { File.Delete(file); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static InvalidDataException TooBig(long maxBytes) => new($"The package is bigger than {maxBytes >> 20} MB. Nothing was imported.");

    /// <summary>The music files a package carries; nothing else gets into the music folder.</summary>
    private static bool IsMusic(string name) => MusicExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    private static bool Ends(string name, string suffix) => name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name that stays inside its folder on every platform, whatever platform the package was made on.</summary>
    private static bool IsPlainFileName(string name) =>
        name.Trim('.', ' ').Length > 0 && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>A path on another computer (<c>\\host\share\…</c>, <c>//host/…</c>). Opening one makes Windows log in
    /// there with the user's account, so paths that were not picked by the user just now must not be opened.</summary>
    public static bool IsNetworkPath(string path) => path.Length > 1 && path[0] is '\\' or '/' && path[1] is '\\' or '/';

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
