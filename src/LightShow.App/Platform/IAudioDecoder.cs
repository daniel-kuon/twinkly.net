using System.ComponentModel;
using System.Diagnostics;

namespace LightShow.App.Platform;

/// <summary>Turns the audio the player cannot read itself (AAC: m4a, aac, mp4) into a 16-bit PCM WAV file. One per
/// platform: Media Foundation on Windows, ffmpeg on Linux, MediaCodec on Android.</summary>
public interface IAudioDecoder
{
    /// <summary>Writes the first audio track of <paramref name="source"/> to <paramref name="wavPath"/> (created or
    /// replaced). Blocks: call it off the UI thread. What it leaves behind when it throws is the caller's to delete.</summary>
    /// <param name="progress">Gets 0..1 where the length is known beforehand; never called otherwise.</param>
    void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default);
}

/// <summary>Which files go through an <see cref="IAudioDecoder"/>, and the WAV copies kept of them.</summary>
public static class DecodedAudio
{
    /// <summary>The file types miniaudio does not read.</summary>
    public static readonly IReadOnlyList<string> Extensions = [".m4a", ".aac", ".mp4"];

    public static bool NeedsDecoding(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>The name is that of a WAV copy (<c>&lt;content hash&gt;.wav</c>), not of a song. Such a file is no
    /// music a package carries or brings: a name like that is only ever given to what this app decoded itself.</summary>
    public static bool IsCache(string path) =>
        Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
        && Path.GetFileNameWithoutExtension(path) is { Length: 64 } name && name.All(Uri.IsHexDigit);

    /// <summary>Where the WAV copies are kept: a folder of the app's own, which no package import and no file picker
    /// writes to (not the music folder).</summary>
    public static string CacheFolder(Workspace workspace) => Path.Combine(workspace.Root, "cache", "decoded");

    /// <summary>The WAV copy of <paramref name="source"/> in <paramref name="cacheFolder"/> (created if missing):
    /// decoded now, or the one kept from before. A kept copy is used only with its note beside it
    /// (<c>&lt;hash&gt;.wav.source</c>: the source's hash and size and the copy's size, written after the copy was
    /// complete) and only if all three still hold; anything else is decoded again. Whole or not there at all: the copy
    /// is written beside its place and moved in when complete.</summary>
    /// <param name="sourceHash">The SHA-256 of the source's content, in hex.</param>
    public static string EnsureWav(IAudioDecoder decoder, string source, string sourceHash, string cacheFolder,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(cacheFolder);
        string wavPath = Path.Combine(cacheFolder, sourceHash + ".wav"), note = wavPath + ".source";
        long sourceSize = new FileInfo(source).Length;
        string Note(long wavSize) => FormattableString.Invariant($"{sourceHash} {sourceSize} {wavSize}");
        try
        {
            if (File.Exists(wavPath) && File.Exists(note) && File.ReadAllText(note) == Note(new FileInfo(wavPath).Length)) return wavPath;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* unreadable: decode again */ }

        string part = $"{wavPath}.{Guid.NewGuid():N}.part";
        try
        {
            decoder.Decode(source, part, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(part) || new FileInfo(part).Length <= WavFile.HeaderSize) throw new InvalidDataException("no sound could be read from the file.");
            File.Delete(note); // never a note that vouches for a copy it was not written for
            long size = new FileInfo(part).Length;
            File.Move(part, wavPath, overwrite: true);
            File.WriteAllText(note, Note(size));
            return wavPath;
        }
        finally
        {
            try { File.Delete(part); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind; it is no .wav, so nothing reads it */ }
        }
    }
}

/// <summary>The header of a 16-bit PCM WAV file.</summary>
public static class WavFile
{
    public const int HeaderSize = 44;

    /// <summary>Writes the 44 header bytes at the stream's position.</summary>
    /// <param name="dataBytes">The length of the samples that follow; clipped to what a WAV file can say (4 GB).</param>
    public static void WriteHeader(Stream to, int sampleRate, int channels, long dataBytes)
    {
        uint data = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        using var w = new BinaryWriter(to, System.Text.Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write(36 + data);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1); // PCM
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 2);
        w.Write((short)(channels * 2));
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(data);
    }
}

/// <summary><see cref="IAudioDecoder"/> through the <c>ffmpeg</c> program, where the system has one (Linux).</summary>
/// <param name="program">The program to start; found on the PATH.</param>
// ponytail: no progress (ffmpeg would have to be asked for the length first); the UI shows a running bar. Parse
// "-progress pipe:1" against the duration if a number is wanted.
public sealed class FfmpegAudioDecoder(string program = "ffmpeg") : IAudioDecoder
{
    /// <summary>What ffmpeg is started with. The file is the user's pick but its content is anyone's: ffmpeg may only
    /// read it as what its name says (an MP4 container or raw AAC, never a playlist such as HLS or concat that names
    /// other files or addresses) and may open nothing but local files. "file:" + the full path keeps a name from
    /// being read as an option or as another protocol.</summary>
    public static IReadOnlyList<string> Arguments(string source, string wavPath) =>
    [
        "-nostdin", "-v", "error", "-y",
        "-protocol_whitelist", "file", "-format_whitelist", "mov,mp4,m4a,3gp,3g2,mj2,aac",
        "-i", "file:" + Path.GetFullPath(source),
        "-vn", "-acodec", "pcm_s16le", "-f", "wav", "file:" + Path.GetFullPath(wavPath),
    ];

    public void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        // As a list: the file names are never read by a shell.
        foreach (string arg in Arguments(source, wavPath)) start.ArgumentList.Add(arg);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException($"m4a, aac and mp4 files need the program '{program}', which was not found. Install it (e.g. 'sudo apt install ffmpeg') and open the file again, or use an mp3, wav or flac file.");
        }
        using (process)
        using (ct.Register(() =>
               {
                   try { process.Kill(entireProcessTree: true); }
                   catch (Exception e) when (e is InvalidOperationException or Win32Exception) { /* already gone */ }
               }))
        {
            string errors = process.StandardError.ReadToEnd(); // "-v error": a few lines at most
            process.WaitForExit();
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new InvalidDataException(errors.Trim() is { Length: > 0 } said ? said : $"{program} ended with code {process.ExitCode}.");
        }
    }
}
