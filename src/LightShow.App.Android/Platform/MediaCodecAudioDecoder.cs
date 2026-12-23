using Android.Media;
using LightShow.App.Platform;

namespace LightShow.App.Android.Platform;

/// <summary><see cref="IAudioDecoder"/> on Android's own decoders (MediaExtractor + MediaCodec): AAC in m4a, aac and
/// mp4, and whatever else the device plays.</summary>
public sealed class MediaCodecAudioDecoder : IAudioDecoder
{
    private const long WaitUs = 10_000;

    public void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
    {
        using var extractor = new MediaExtractor();
        MediaCodec? codec = null;
        try
        {
            extractor.SetDataSource(source);
            MediaFormat? format = null;
            for (int i = 0; i < extractor.TrackCount && format == null; i++)
                if (extractor.GetTrackFormat(i) is { } f && f.GetString(MediaFormat.KeyMime)?.StartsWith("audio/", StringComparison.Ordinal) == true)
                {
                    extractor.SelectTrack(i);
                    format = f;
                }
            if (format == null) throw new InvalidDataException("the file has no sound track.");
            long lengthUs = format.ContainsKey(MediaFormat.KeyDuration) ? format.GetLong(MediaFormat.KeyDuration) : 0;
            int rate = format.GetInteger(MediaFormat.KeySampleRate), channels = format.GetInteger(MediaFormat.KeyChannelCount);

            codec = MediaCodec.CreateDecoderByType(format.GetString(MediaFormat.KeyMime)!);
            codec.Configure(format, null, null, MediaCodecConfigFlags.None); // 16-bit PCM out unless asked otherwise
            codec.Start();

            using var wav = File.Create(wavPath);
            wav.Write(new byte[WavFile.HeaderSize]); // filled in at the end, when rate, channels and length are known
            var info = new MediaCodec.BufferInfo();
            var block = Array.Empty<byte>();
            bool fed = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!fed && codec.DequeueInputBuffer(WaitUs) is >= 0 and var input)
                {
                    int size = extractor.ReadSampleData(codec.GetInputBuffer(input)!, 0);
                    if (size < 0)
                    {
                        codec.QueueInputBuffer(input, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                        fed = true;
                    }
                    else
                    {
                        long at = extractor.SampleTime;
                        codec.QueueInputBuffer(input, 0, size, at, MediaCodecBufferFlags.None);
                        extractor.Advance();
                        if (lengthUs > 0) progress?.Invoke(Math.Clamp((double)at / lengthUs, 0, 1));
                    }
                }

                int output = codec.DequeueOutputBuffer(info, WaitUs);
                if (output == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    // What really comes out, e.g. twice the rate the container names for HE-AAC.
                    var actual = codec.OutputFormat;
                    rate = actual.GetInteger(MediaFormat.KeySampleRate);
                    channels = actual.GetInteger(MediaFormat.KeyChannelCount);
                }
                if (output < 0) continue; // nothing yet
                if (info.Size > 0)
                {
                    if (block.Length < info.Size) block = new byte[info.Size];
                    var buffer = codec.GetOutputBuffer(output)!;
                    buffer.Position(info.Offset);
                    buffer.Get(block, 0, info.Size);
                    wav.Write(block, 0, info.Size);
                    DecodedAudio.CheckSize(wav.Length, (long)rate * channels * 2); // "too long" for a file made to fill the storage
                }
                codec.ReleaseOutputBuffer(output, false);
                if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) break;
            }
            long data = wav.Length - WavFile.HeaderSize;
            wav.Position = 0;
            WavFile.WriteHeader(wav, rate, channels, data);
        }
        catch (Java.Lang.Exception e) // MediaCodec.CodecException, IllegalStateException, IOException: the file or the device's decoder
        {
            throw new InvalidDataException($"Android could not decode the file ({e.Message}).", e);
        }
        finally
        {
            if (codec != null)
            {
                try { codec.Stop(); }
                catch (Java.Lang.Exception) { /* never started, or already failed */ }
                codec.Release();
            }
        }
    }
}
