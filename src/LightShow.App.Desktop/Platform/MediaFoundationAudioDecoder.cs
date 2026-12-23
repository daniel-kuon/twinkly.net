using System.Runtime.InteropServices;
using LightShow.App.Platform;
using NAudio.Wave;

namespace LightShow.App.Desktop.Platform;

/// <summary><see cref="IAudioDecoder"/> on Windows' own Media Foundation (through NAudio): reads what Windows
/// plays, AAC in m4a, aac and mp4 among it. Windows only; Linux uses <see cref="FfmpegAudioDecoder"/>.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MediaFoundationAudioDecoder : IAudioDecoder
{
    public void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            using var reader = new MediaFoundationReader(source); // PCM out, in the file's own rate and channels
            using var writer = new WaveFileWriter(wavPath, reader.WaveFormat);
            var block = new byte[reader.WaveFormat.AverageBytesPerSecond]; // a second at a time
            long total = reader.Length, done = 0; // the length is Media Foundation's estimate
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = reader.Read(block, 0, block.Length);
                if (n <= 0) break;
                writer.Write(block, 0, n);
                done += n;
                DecodedAudio.CheckSize(done, reader.WaveFormat.AverageBytesPerSecond); // "too long" for a file made to fill the disk
                if (total > 0) progress?.Invoke(Math.Min(1, (double)done / total));
            }
        }
        catch (COMException e)
        {
            // E.g. a Windows "N" edition without the Media Feature Pack, or a file that is not what its name says.
            throw new InvalidDataException($"Windows could not decode the file ({e.Message.Trim()}). On Windows N editions, install the Media Feature Pack.", e);
        }
    }
}
