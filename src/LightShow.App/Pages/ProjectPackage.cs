using System.IO.Compression;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>Moves a project between devices as one <c>.lightshow</c> file: a zip with <c>installations/&lt;id&gt;.json</c>
/// (and <c>&lt;id&gt;.stops.json</c>, the camera stops of its scan, so more can be added where it arrives),
/// <c>shows/&lt;name&gt;.show.json</c>, <c>music/&lt;hash&gt;.analysis.json</c> and, if wanted, the music files as
/// <c>music/&lt;file&gt;</c>.</summary>
public static class ProjectPackage
{
    public const string Extension = ".lightshow";
    private const string Installations = "installations", Shows = "shows", Music = "music";
    private const string Json = ".json", ShowSuffix = ".show.json", AnalysisSuffix = ".analysis.json", StopsSuffix = ".stops", DraftSuffix = ".stops.draft";
    private const int MaxEntries = 2000;
    /// <summary>The music file types the app opens and a package may carry.</summary>
    public static IReadOnlyList<string> MusicExtensions { get; } = [".mp3", ".wav", ".ogg", ".flac", .. Platform.DecodedAudio.Extensions];

    /// <summary>Writes the package to <paramref name="to"/> (left open). What this app's own import would refuse is left
    /// out (data saved before the name rules: long or invisible-character names) and named in the result; the rest is
    /// exported. A device group whose name is no short line is renamed in the package.</summary>
    /// <param name="includeMusic">Also the music files in the workspace's music folder. A path written in a show is never
    /// followed: a show that came from somewhere else could name any file of this computer, which would then leave it
    /// inside the package.</param>
    /// <returns>One line per thing left out or renamed, and why; empty if the package is complete.</returns>
    public static IReadOnlyList<string> Export(Workspace ws, IEnumerable<string> installationIds, IEnumerable<string> showNames, bool includeMusic, Stream to)
    {
        var notes = new List<string>();
        static string Shown(string name) => NetText.OneLine(name, 40, "…");
        using var zip = new ZipArchive(to, ZipArchiveMode.Create, leaveOpen: true);
        foreach (string id in installationIds)
        {
            if (!IsPackageName(id) || id.EndsWith(StopsSuffix, StringComparison.OrdinalIgnoreCase) || id.EndsWith(DraftSuffix, StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"Installation '{Shown(id)}' was left out: its id is no short plain file name (at most {MaxName} characters, no invisible characters).");
                continue;
            }
            string file = Path.Combine(ws.InstallationsFolder, id + Json), entry = $"{Installations}/{id}{Json}";
            if (ShortGroups(ws, file) is { } fixedInst)
            {
                string temp = Path.Combine(ws.Root, ".export-" + Guid.NewGuid().ToString("N") + Json);
                try
                {
                    InstallationStore.Save(fixedInst, temp);
                    zip.CreateEntryFromFile(temp, entry);
                }
                finally { File.Delete(temp); }
                notes.Add($"Installation '{Shown(id)}': a device group name was cut to a short line.");
            }
            else zip.CreateEntryFromFile(file, entry);
            string stops = Path.Combine(ws.InstallationsFolder, id + StopsSuffix + Json);
            if (File.Exists(stops)) zip.CreateEntryFromFile(stops, $"{Installations}/{id}{StopsSuffix}{Json}");
        }
        foreach (string name in showNames)
        {
            if (!IsPackageName(name)) notes.Add($"Show '{Shown(name)}' was left out: its name is no short plain file name (at most {MaxName} characters, no invisible characters).");
            else zip.CreateEntryFromFile(Path.Combine(ws.ShowsFolder, name + ShowSuffix), $"{Shows}/{name}{ShowSuffix}");
        }
        foreach (string file in Directory.EnumerateFiles(ws.MusicFolder))
        {
            string name = Path.GetFileName(file);
            if (!(name.EndsWith(AnalysisSuffix, StringComparison.OrdinalIgnoreCase) || includeMusic && IsMusic(file))) continue;
            if (name != NetText.OneLine(name, 128)) notes.Add($"Music file '{Shown(name)}' was left out: its name is longer than 128 characters or holds invisible characters.");
            else zip.CreateEntryFromFile(file, $"{Music}/{name}");
        }
        return notes;
    }

    /// <summary>The installation with its group names made short lines, or null if they are fine (or it cannot be read:
    /// then the file goes in as it is and the import says what is wrong).</summary>
    private static Installation? ShortGroups(Workspace ws, string file)
    {
        Installation inst;
        try { inst = InstallationStore.Load(file); }
        catch (InvalidDataException) { return null; }
        if (inst.DeviceGroups.Keys.All(g => g.Length > 0 && g == NetText.OneLine(g, MaxName))) return null;
        var groups = new Dictionary<string, List<string>>();
        foreach (var (name, members) in inst.DeviceGroups)
        {
            string line = NetText.OneLine(name, MaxName).Trim() is { Length: > 0 } clean ? clean : "Group";
            groups[groups.ContainsKey(line) ? Unique(line, groups.ContainsKey, MaxName) : line] = members;
        }
        inst.DeviceGroups = groups;
        return inst;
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
            // A stream that cannot seek (Android's document picker) would be read into memory whole by ZipArchive,
            // however big it is: it goes to a file first, up to the limit.
            using var copy = from.CanSeek ? null : CopyToFile(from, temp, maxBytes);
            ZipArchive zip;
            try { zip = new ZipArchive(copy ?? from, ZipArchiveMode.Read, leaveOpen: true); }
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
                // The part before the suffix becomes a file name of its own (the id, the show's name). An id never
                // ends in ".stops" or ".stops.draft": "<id>.stops.json" is the stops of <id> (checked below), and
                // a draft does not travel.
                bool belongs = parts.Length == 2 && IsPlainFileName(parts[1]) && parts[0] switch
                {
                    Installations => IsInstallationFile(parts[1]),
                    Shows => Ends(parts[1], ShowSuffix) && IsPackageName(parts[1][..^ShowSuffix.Length]),
                    Music => (Ends(parts[1], AnalysisSuffix) || IsMusic(parts[1])) && parts[1] == NetText.OneLine(parts[1], 128),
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
            var stops = new Dictionary<string, SavedStops>(StringComparer.OrdinalIgnoreCase); // by installation id
            try
            {
                foreach (var (folder, name, path) in files)
                    if (folder == Installations && StopsOf(name) is { } of)
                        stops[of] = Workspace.ReadStops(path) is { Stops: not null, Angles: not null, Chain: not null } s && s.Version <= SavedStops.CurrentVersion && s.Stops.Count == s.Angles.Count
                            ? s
                            : throw new InvalidDataException($"The views of installation '{of}' in the package are damaged or from a newer release.");
                    else if (folder == Installations) installations.Add((name[..^Json.Length], InstallationStore.Load(path), path));
                    else if (folder == Shows) shows.Add((name[..^ShowSuffix.Length], ShowStore.Load(path), path));
                    else if (Ends(name, AnalysisSuffix)) MusicAnalysisStore.Load(path);
            }
            catch (InvalidDataException e)
            {
                throw new InvalidDataException($"{e.Message.Replace(temp + Path.DirectorySeparatorChar, "package file ")} Nothing was imported.", e);
            }
            foreach (var (id, inst, _) in installations) Check(id, inst);
            if (stops.Keys.FirstOrDefault(id => !installations.Exists(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase))) is { } orphan)
                throw new InvalidDataException($"The package contains scan views for an installation '{orphan}' that is not in it. Nothing was imported.");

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
                            n => File.Exists(Path.Combine(ws.MusicFolder, n + Path.GetExtension(name))), 128 - Path.GetExtension(name).Length) + Path.GetExtension(name));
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
                    string newId = File.Exists(target) ? Unique(id, n => File.Exists(Path.Combine(ws.InstallationsFolder, n + Json)), MaxName) : id;
                    if (newId != id) inst.Name = Unique(inst.Name, n => InstallationChoice.Load(ws).Any(c => c.Name == n), 60);
                    written.Add(Path.Combine(ws.InstallationsFolder, newId + Json));
                    ws.SaveInstallation(newId, inst);
                    if (stops.TryGetValue(id, out var scan))
                    {
                        written.Add(Path.Combine(ws.InstallationsFolder, newId + StopsSuffix + Json));
                        ws.SaveStops(newId, scan);
                    }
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
                    string newName = File.Exists(target) ? Unique(name, n => File.Exists(Path.Combine(ws.ShowsFolder, n + ShowSuffix)), MaxName) : name;
                    written.Add(Path.Combine(ws.ShowsFolder, newName + ShowSuffix));
                    ws.SaveShow(newName, show);
                    report.Add(newName == name ? $"Show '{name}'." : $"Show '{name}' as '{newName}' (another show of that name is here already).");
                    if (musicMissing) report.Add($"  The music of '{newName}' is not in the package: pick it again on the Show screen.");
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

    private const int MaxDeviceLeds = 10_000, MaxLeds = 100_000, MaxName = 64;

    /// <summary>An installation of a package is somebody else's word: what the app would choke on (huge LED counts,
    /// LEDs of devices it does not have, positions that are no numbers) or carry on (text that is no short line, an
    /// address that is none) is refused before anything is written. Names are made one line of at most 60 characters.</summary>
    /// <exception cref="InvalidDataException">Something is wrong with it; the message says what.</exception>
    private static void Check(string id, Installation inst)
    {
        if (Problem() is { } reason)
            throw new InvalidDataException($"Installation '{NetText.OneLine(id, 40, "…")}' in the package: {reason}. Nothing was imported.");
        inst.Name = NetText.OneLine(inst.Name, 60).Trim() is { Length: > 0 } name ? name : NetText.OneLine(id, 60);
        for (int i = 0; i < inst.Devices.Count; i++)
            inst.Devices[i] = inst.Devices[i] with { Name = NetText.OneLine(inst.Devices[i].Name, 60).Trim() is { Length: > 0 } n ? n : inst.Devices[i].Id };

        static bool IsShortLine(string? text) => text is { Length: > 0 } && text == NetText.OneLine(text, 64);

        string? Problem()
        {
            if (inst.Devices == null || inst.Leds == null) return "a list is missing"; // the store refuses these already
            if (inst.Devices.Contains(null!)) return "a device is empty";
            if (inst.Leds.Contains(null!)) return "an LED is empty";
            foreach (var (group, members) in inst.DeviceGroups)
                if (!IsShortLine(group) || members == null || members.Exists(m => inst.Devices.TrueForAll(d => d.Id != m)))
                    return "a device group has a name that is no short line, or members that are not devices of it";
            var sizes = new Dictionary<string, int>();
            long all = 0;
            foreach (var d in inst.Devices)
            {
                if (!IsShortLine(d.Id) || !IsShortLine(d.Driver)) return "a device's id or driver is not a short line of text";
                if (d.PixelCount is <= 0 or > MaxDeviceLeds) return $"device '{d.Id}' has {d.PixelCount} LEDs; a device has 1 to {MaxDeviceLeds}";
                if (d.Address is not { Length: > 0 and <= 253 } || !ViewModels.DevicesViewModel.IsAddress(d.Address))
                    return $"the address of device '{d.Id}' is not an IP address or host name";
                if (!Enum.IsDefined(d.Format) || !Enum.IsDefined(d.Output)) return $"device '{d.Id}' has a color format or output mode this program does not know";
                if (!sizes.TryAdd(d.Id, d.PixelCount)) return $"two devices have the id '{d.Id}'";
                all += d.PixelCount;
            }
            if (all > MaxLeds) return $"its devices have {all} LEDs; an installation has at most {MaxLeds}";

            var seen = new HashSet<LedRef>();
            foreach (var led in inst.Leds)
            {
                if (led.Ref.DeviceId == null || !sizes.TryGetValue(led.Ref.DeviceId, out int size)) return "an LED belongs to a device that is not in it";
                if (led.Ref.LocalIndex < 0 || led.Ref.LocalIndex >= size) return $"LED {led.Ref.LocalIndex} of device '{led.Ref.DeviceId}' is not on that device";
                if (!seen.Add(led.Ref)) return $"LED {led.Ref.LocalIndex} of device '{led.Ref.DeviceId}' is there twice";
                if (!float.IsFinite(led.Position.X) || !float.IsFinite(led.Position.Y) || !float.IsFinite(led.Position.Z))
                    return $"the position of LED {led.Ref.LocalIndex} of device '{led.Ref.DeviceId}' is not a number";
            }
            return null;
        }
    }

    /// <summary>A show or installation name from a package: a file name the workspace takes, and also one short line (Linux
    /// and Android allow line breaks and 250 characters in a file name; names reach the reports and the pickers).</summary>
    private static bool IsPackageName(string name) => Workspace.IsFileName(name) && name == NetText.OneLine(name, MaxName);

    /// <summary>"&lt;id&gt;.json" or "&lt;id&gt;.stops.json" with an id the workspace takes.</summary>
    private static bool IsInstallationFile(string name)
    {
        if (!Ends(name, Json)) return false;
        string id = StopsOf(name) ?? name[..^Json.Length];
        return IsPackageName(id) && !id.EndsWith(StopsSuffix, StringComparison.OrdinalIgnoreCase) && !id.EndsWith(DraftSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The installation id if this file name is one's stops ("&lt;id&gt;.stops.json"), else null.</summary>
    private static string? StopsOf(string name) =>
        Ends(name, StopsSuffix + Json) ? name[..^(StopsSuffix.Length + Json.Length)] : null;

    /// <summary>The stream's content as a file in <paramref name="folder"/> that is deleted when it is closed.</summary>
    /// <exception cref="InvalidDataException">It is longer than <paramref name="maxBytes"/>.</exception>
    private static FileStream CopyToFile(Stream from, string folder, long maxBytes)
    {
        Directory.CreateDirectory(folder);
        var file = new FileStream(Path.Combine(folder, "package"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            for (int read; (read = from.Read(buffer)) > 0; file.Write(buffer, 0, read))
                if ((total += read) > maxBytes) throw TooBig(maxBytes);
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static InvalidDataException TooBig(long maxBytes) => new($"The package is bigger than {maxBytes >> 20} MB. Nothing was imported.");

    /// <summary>The music files a package carries; nothing else gets into the music folder.</summary>
    /// <remarks>Never a file named like the app's own WAV copies (<c>&lt;hash&gt;.wav</c>): those are made here, not
    /// carried, and one that came from elsewhere must not pass for the copy of some song.</remarks>
    private static bool IsMusic(string name) =>
        MusicExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) && !Platform.DecodedAudio.IsCache(name);

    private static bool Ends(string name, string suffix) => name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name that stays inside its folder on every platform, whatever platform the package was made on.</summary>
    private static bool IsPlainFileName(string name) =>
        name.Trim('.', ' ').Length > 0 && name.IndexOfAny(['/', '\\', ':']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    /// <summary>A path on another computer (<c>\\host\share\…</c>, <c>//host/…</c>). Opening one makes Windows log in
    /// there with the user's account, so paths that were not picked by the user just now must not be opened. Also the
    /// other spellings Windows takes for one: device paths (<c>\\?\UNC\host\…</c>, <c>\\.\…</c>, <c>\??\UNC\…</c>),
    /// a <c>file://host/…</c> address, and whatever the system itself makes a share path of.</summary>
    public static bool IsNetworkPath(string path)
    {
        static bool Slash(char c) => c is '\\' or '/';
        if (path.Length > 1 && Slash(path[0]) && Slash(path[1])) return true; // \\host, //host, \\?\, \\.\
        if (path.Length > 3 && Slash(path[0]) && path[1] == '?' && path[2] == '?' && Slash(path[3])) return true; // \??\ (NT object path)
        try
        {
            string full = Path.GetFullPath(path);
            return (full.Length > 1 && Slash(full[0]) && Slash(full[1])) || (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            return false; // no path at all: opening it fails by itself
        }
    }

    /// <summary>The file name of a path written on any platform.</summary>
    private static string FileNameOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>"name (2)", "name (3)", … the first one not <paramref name="taken"/>; the name is cut so that the whole
    /// stays within <paramref name="max"/> characters.</summary>
    private static string Unique(string name, Func<string, bool> taken, int max)
    {
        for (int n = 2; ; n++)
        {
            string suffix = $" ({n})", candidate = NetText.OneLine(name, max - suffix.Length) + suffix;
            if (!taken(candidate)) return candidate;
        }
    }

    private static bool SameContent(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
}
