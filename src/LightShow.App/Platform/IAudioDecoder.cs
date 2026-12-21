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

    /// <summary>The name is that of a kept WAV copy (<c>&lt;content hash&gt;.wav</c>), not of a song the user put there.</summary>
    public static bool IsCache(string path) =>
        Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
        && Path.GetFileNameWithoutExtension(path) is { Length: 64 } name && name.All(Uri.IsHexDigit);

    /// <summary>The WAV copy of <paramref name="source"/> at <paramref name="wavPath"/>: decoded now, or the one kept
    /// from before. Whole or not there at all: it is written beside its place and moved in when complete.</summary>
    public static string EnsureWav(IAudioDecoder decoder, string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
    {
        if (File.Exists(wavPath)) return wavPath;
        string part = $"{wavPath}.{Guid.NewGuid():N}.part";
        try
        {
            decoder.Decode(source, part, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(part) || new FileInfo(part).Length <= WavFile.HeaderSize) throw new InvalidDataException("no sound could be read from the file.");
            File.Move(part, wavPath, overwrite: true); // another load of the same song may have been first: same content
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
    public void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        // As a list: the file names are never read as options or by a shell.
        foreach (string arg in (string[])["-nostdin", "-v", "error", "-y", "-i", source, "-vn", "-acodec", "pcm_s16le", "-f", "wav", wavPath])
            start.ArgumentList.Add(arg);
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
