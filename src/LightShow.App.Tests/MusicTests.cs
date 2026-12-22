using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;
using LightShow.App.Views;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class MusicTests : IDisposable
{
    private const int Leds = 8;

    /// <summary>Plays nothing; the test says where the music is and which device it comes out of.</summary>
    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public double PositionSeconds { get; set; }
        public double DurationSeconds { get; set; } = 10;
        public bool IsPlaying { get; private set; }
        public string? OutputDeviceName { get; set; } = "Speakers";
        public event Action? DeviceChanged;
        public double Volume { get; set; } = 1;
        public int Loads, Decodes;
        public bool Loop;
        /// <summary>The file loaded last, and the one decoded for analysis last.</summary>
        public string? LoadedFile, DecodedFile;

        public void Load(Stream audio, bool loop = false)
        {
            LoadedFile = (audio as FileStream)?.Name;
            audio.Dispose();
            Loads++;
            Loop = loop;
            IsPlaying = false;
            PositionSeconds = 0;
        }

        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Seek(double seconds) => PositionSeconds = seconds;

        /// <summary>Whatever the file holds: ten seconds with a click every half second.</summary>
        public (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default)
        {
            Decodes++;
            DecodedFile = (audio as FileStream)?.Name;
            const int rate = 22050;
            var mono = new float[rate * 10];
            for (int click = rate / 4; click < mono.Length; click += rate / 2)
                for (int i = 0; i < 400; i++)
                    mono[click + i] = MathF.Sin(i * 0.5f) * (1 - i / 400f);
            progress?.Invoke(1);
            return (mono, rate);
        }

        public void SwitchTo(string? device)
        {
            OutputDeviceName = device;
            DeviceChanged?.Invoke();
        }

        public void Dispose() { }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-music-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _workspace;
    private readonly AppSettings _settings = new();
    private readonly FakeAudioPlayer _player = new();
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly OutputEngine _engine;
    private readonly List<Rgb[]> _frames = [];
    private readonly string _song;

    public MusicTests()
    {
        _workspace = Workspace.Open(_root);
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
        _engine.FrameRendered += f => { lock (_frames) _frames.Add(f); };
        _workspace.SaveInstallation("tree", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "dev", Leds, ColorFormat.Rgb)]));
        _song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(_song, [1, 2, 3]);
    }

    public void Dispose()
    {
        _engine.StopAsync().Wait(TimeSpan.FromSeconds(10));
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private CalibrationViewModel Calibration() => new(_workspace, _settings, _player, _engine, a => a());
    private MusicViewModel Music(CalibrationViewModel? calibration = null, IAudioDecoder? decoder = null) =>
        new(_workspace, _settings, _player, calibration ?? Calibration(), a => a(), decoder);

    /// <summary>The timeline editor over the same fakes: it is what plays a song with the lights.</summary>
    private TimelineViewModel Timeline(MusicViewModel music, ShowDocument? document = null) =>
        new(_workspace, _settings, _engine, music, _player, null, _time, a => a(), document ?? new ShowDocument(_workspace, new FakeTimeProvider(), a => a()));

    /// <summary>Writes a second of silence as WAV, whatever the source holds.</summary>
    private sealed class FakeDecoder : IAudioDecoder
    {
        public int Calls;
        public Action? Before;

        public void Decode(string source, string wavPath, Action<double>? progress = null, CancellationToken ct = default)
        {
            Calls++;
            using var wav = File.Create(wavPath);
            WavFile.WriteHeader(wav, 8000, 1, 16000);
            wav.Write(new byte[8000]); // half of it written …
            Before?.Invoke();          // … when the test cancels or fails it
            ct.ThrowIfCancellationRequested();
            wav.Write(new byte[8000]);
            progress?.Invoke(1);
        }
    }

    private string Song(string name)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [4, 5, 6, 7]);
        return path;
    }

    private static string HashOf(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task The_volume_goes_to_the_player_and_the_settings_and_never_into_the_analysis()
    {
        var music = Music();
        Assert.Equal(100, music.Volume);
        Assert.Equal(1, _player.Volume);
        await music.LoadAsync(_song);
        var analysis = music.Analysis;

        var changed = new List<string?>();
        music.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        music.Volume = 35;
        Assert.Equal(0.35, _player.Volume, 6);
        Assert.Equal(35, _settings.MusicVolume);
        Assert.Contains(nameof(MusicViewModel.Volume), changed);
        Assert.Same(analysis, music.Analysis);
        Assert.Equal(1, _player.Decodes);

        music.Volume = 250; // out of range: held at the ends
        Assert.Equal(100, music.Volume);
        music.Volume = -3;
        Assert.Equal(0, music.Volume);
        Assert.Equal(0, _player.Volume);

        // Kept: saved with the settings, and the next start plays as loud as the last one.
        music.Volume = 60;
        _workspace.SaveSettings(_settings);
        var later = new MusicViewModel(_workspace, _workspace.LoadSettings(), _player, Calibration(), a => a());
        Assert.Equal(60, later.Volume);
        Assert.Equal(0.6, _player.Volume, 6);
    }

    [AvaloniaFact]
    public void The_volume_slider_shows_on_the_music_panel_and_moves_the_volume()
    {
        var music = Music();
        var window = new Window { Width = 800, Height = 700, Content = new MusicView { DataContext = music } };
        window.Show();

        var slider = window.GetVisualDescendants().OfType<MusicVolumeView>().Single().GetVisualDescendants().OfType<Slider>().Single();
        Assert.Equal(100, slider.Value);
        slider.Value = 20;
        Assert.Equal(0.2, _player.Volume, 6);
        window.Close();
    }

    [Theory]
    [InlineData("song.m4a")]
    [InlineData("song.AAC")]
    [InlineData("clip.mp4")]
    public async Task An_aac_file_is_decoded_to_a_wav_once_and_played_and_analysed_from_it(string name)
    {
        string song = Song(name), hash = HashOf(song);
        string wav = Path.Combine(DecodedAudio.CacheFolder(_workspace), hash + ".wav");
        var decoder = new FakeDecoder();
        var music = Music(decoder: decoder);

        await music.LoadAsync(song);

        Assert.Equal(song, music.FilePath); // the show keeps the file the user picked
        Assert.NotNull(music.Analysis);
        Assert.Equal(1, decoder.Calls);
        Assert.Equal(WavFile.HeaderSize + 16000, new FileInfo(wav).Length);
        Assert.Equal(wav, _player.DecodedFile);
        Assert.Equal(wav, _player.LoadedFile);
        Assert.True(File.Exists(Path.Combine(_workspace.MusicFolder, hash + ".analysis.json"))); // by the picked file's content
        Assert.Equal([hash + ".wav", hash + ".wav.source"], Directory.GetFiles(DecodedAudio.CacheFolder(_workspace)).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder, "*.wav")); // nothing of it where packages and pickers write

        // Again, and as after a restart: the WAV and the analysis are there.
        await music.LoadAsync(song);
        await Music(decoder: decoder).LoadAsync(song);
        Assert.Equal(1, decoder.Calls);
        Assert.Equal(1, _player.Decodes);
        Assert.Equal(wav, _player.LoadedFile);

        // The WAV went missing (cleaned up), the analysis is kept: decoded again for playing, not analysed again.
        File.Delete(wav);
        await music.LoadAsync(song);
        Assert.Equal(2, decoder.Calls);
        Assert.Equal(1, _player.Decodes);
        Assert.True(File.Exists(wav));
    }

    [Fact]
    public async Task A_cancelled_or_failed_decode_leaves_no_wav_behind()
    {
        string song = Song("song.m4a");
        var decoder = new FakeDecoder();
        var music = Music(decoder: decoder);

        decoder.Before = () => music.CancelCommand.Execute(null);
        await music.LoadAsync(song);
        Assert.Equal("Cancelled.", music.Status);

        decoder.Before = () => throw new InvalidDataException("not really AAC.");
        await music.LoadAsync(song);
        Assert.Equal("'song.m4a' could not be read: not really AAC.", music.Status);

        Assert.Null(music.FilePath);
        Assert.False(music.IsBusy);
        Assert.Equal(0, _player.Loads);
        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder));
        Assert.Empty(Directory.GetFiles(DecodedAudio.CacheFolder(_workspace)));
    }

    /// <summary>A WAV that sits where a song's copy would be is not played as that song unless this app's own note
    /// vouches for it: not one put into the music folder (a package's place), not one in the cache without a note,
    /// with another song's note, or of another size than the note says.</summary>
    [Fact]
    public async Task A_wav_that_only_has_the_name_of_a_songs_copy_is_not_played_for_it()
    {
        string song = Song("song.m4a"), hash = HashOf(song), cache = DecodedAudio.CacheFolder(_workspace);
        string wav = Path.Combine(cache, hash + ".wav"), planted = Path.Combine(_workspace.MusicFolder, hash + ".wav");
        byte[] other = [.. Enumerable.Repeat((byte)0x55, 500)];
        var decoder = new FakeDecoder();
        var music = Music(decoder: decoder);

        File.WriteAllBytes(planted, other); // in the music folder: never looked at
        await music.LoadAsync(song);
        Assert.Equal(1, decoder.Calls);
        Assert.Equal(wav, _player.LoadedFile);
        Assert.Equal(other, File.ReadAllBytes(planted));
        string note = File.ReadAllText(wav + ".source");
        Assert.Equal($"{hash} 4 {WavFile.HeaderSize + 16000}", note);

        File.Delete(wav + ".source"); // in the cache, without a note
        File.WriteAllBytes(wav, other);
        await music.LoadAsync(song);
        Assert.Equal(2, decoder.Calls);
        Assert.Equal(WavFile.HeaderSize + 16000, new FileInfo(wav).Length);

        File.WriteAllBytes(wav, other); // the note is of the copy that was there before: the size differs
        await music.LoadAsync(song);
        Assert.Equal(3, decoder.Calls);
        Assert.Equal(WavFile.HeaderSize + 16000, new FileInfo(wav).Length);

        File.WriteAllText(wav + ".source", note.Replace(hash, new string('0', 64))); // another song's note
        await music.LoadAsync(song);
        Assert.Equal(4, decoder.Calls);
        Assert.Equal(note, File.ReadAllText(wav + ".source"));

        await music.LoadAsync(song); // and the app's own copy is reused
        Assert.Equal(4, decoder.Calls);
    }

    [Fact]
    public async Task Without_a_decoder_an_aac_file_is_refused_with_a_reason_and_other_files_never_ask_for_one()
    {
        var music = Music();
        await music.LoadAsync(Song("song.m4a"));
        Assert.Equal("'song.m4a' could not be read: .m4a files cannot be read on this device. Use an mp3, wav or flac file.", music.Status);
        Assert.Null(music.FilePath);

        var decoder = new FakeDecoder();
        music = Music(decoder: decoder);
        await music.LoadAsync(_song); // wav: straight into the player
        Assert.Equal(0, decoder.Calls);
        Assert.Equal(_song, _player.LoadedFile);
        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder, "*.wav"));
    }

    [Theory]
    [InlineData(@"\\192.0.2.1\share\song.m4a")]
    [InlineData("//192.0.2.1/share/song.m4a")]
    public async Task An_aac_file_on_a_network_share_is_not_touched(string path)
    {
        var decoder = new FakeDecoder();
        var music = Music(decoder: decoder);
        await music.LoadAsync(path);
        Assert.Contains("network share is not opened", music.Status);
        Assert.Equal(0, decoder.Calls);
    }

    [Fact]
    public void The_picker_and_the_packages_take_the_same_music_files_aac_among_them()
    {
        Assert.Equal([".mp3", ".wav", ".ogg", ".flac", ".m4a", ".aac", ".mp4"], LightShow.App.Pages.ProjectPackage.MusicExtensions);
        Assert.Equal(["*.mp3", "*.wav", "*.ogg", "*.flac", "*.m4a", "*.aac", "*.mp4"], StorageFilePicker.MusicPatterns);
        Assert.True(DecodedAudio.NeedsDecoding("a.M4A") && DecodedAudio.NeedsDecoding("a.aac") && DecodedAudio.NeedsDecoding("a.mp4"));
        Assert.False(DecodedAudio.NeedsDecoding("a.mp3") || DecodedAudio.NeedsDecoding("a.wav") || DecodedAudio.NeedsDecoding("m4a"));
    }

    [Fact]
    public void A_package_carries_the_m4a_but_not_the_wav_made_of_it()
    {
        string m4a = Path.Combine(_workspace.MusicFolder, "song.m4a"), own = Path.Combine(_workspace.MusicFolder, "own.wav");
        string copy = Path.Combine(_workspace.MusicFolder, new string('A', 64) + ".wav");
        foreach (string f in (string[])[m4a, own, copy]) File.WriteAllText(f, "la la");
        using var package = new MemoryStream();

        LightShow.App.Pages.ProjectPackage.Export(_workspace, [], [], includeMusic: true, package);
        using (var zip = new System.IO.Compression.ZipArchive(package, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true))
            Assert.Equal(["music/own.wav", "music/song.m4a"], zip.Entries.Select(e => e.FullName).Order());

        var other = Workspace.Open(Path.Combine(_root, "other"));
        package.Position = 0;
        var report = LightShow.App.Pages.ProjectPackage.Import(other, package);
        Assert.Contains("Music 'song.m4a'.", report);
        Assert.True(File.Exists(Path.Combine(other.MusicFolder, "song.m4a")));
    }

    [Theory]
    [InlineData("music/{0}.wav")]
    [InlineData("music/{0}.WAV")]
    [InlineData("cache/decoded/{0}.wav")]
    [InlineData("cache/x.wav")]
    public void A_package_that_brings_a_file_named_like_a_wav_copy_is_refused_whole(string entry)
    {
        string name = string.Format(entry, new string('a', 32) + new string('B', 32));
        using var package = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(package, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var good = zip.CreateEntry("music/fine.wav").Open()) good.Write("la la"u8);
            using (var bad = zip.CreateEntry(name).Open()) bad.Write("la la"u8);
        }
        package.Position = 0;

        var e = Assert.Throws<InvalidDataException>(() => LightShow.App.Pages.ProjectPackage.Import(_workspace, package));
        Assert.Contains($"'{name}', which does not belong in a LightShow package", e.Message);
        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder));
        Assert.False(Directory.Exists(DecodedAudio.CacheFolder(_workspace)));
    }

    [Fact]
    public void Ffmpeg_reads_the_file_only_as_mp4_or_aac_and_opens_only_local_files()
    {
        string song = Song("song.m4a"), wav = Path.Combine(_root, "out.wav");
        var args = FfmpegAudioDecoder.Arguments(song, wav).ToList();

        int input = args.IndexOf("-i");
        Assert.Equal("file:" + song, args[input + 1]);
        // Both limits are input options: they stand before -i.
        Assert.InRange(args.IndexOf("-protocol_whitelist"), 0, input - 2);
        Assert.Equal("file", args[args.IndexOf("-protocol_whitelist") + 1]);
        Assert.InRange(args.IndexOf("-format_whitelist"), 0, input - 2);
        string[] formats = args[args.IndexOf("-format_whitelist") + 1].Split(',');
        Assert.Contains("mov", formats);
        Assert.Contains("aac", formats);
        Assert.DoesNotContain(formats, f => f is "hls" or "concat" or "dash" or "applehttp" or "image2" or "lavfi" or "sdp" or "rtsp");
        Assert.Equal("file:" + wav, args[^1]);
        Assert.Equal("wav", args[args.IndexOf("-f") + 1]);
        // Output options, after -i: three hours of sound at most, and no more bytes than are refused afterwards.
        Assert.Equal("10800", args[args.IndexOf("-t") + 1]);
        Assert.InRange(args.IndexOf("-t"), input + 2, args.Count - 3);
        Assert.InRange(long.Parse(args[args.IndexOf("-fs") + 1]), DecodedAudio.MaxBytes + 1, DecodedAudio.MaxBytes + (16 << 20));

        // A relative or odd name is made a full local path, never an option or an address.
        Assert.Equal("file:" + Path.GetFullPath("-y.m4a"), FfmpegAudioDecoder.Arguments("-y.m4a", wav)[input + 1]);
        Assert.All(FfmpegAudioDecoder.Arguments("-y.m4a", "-o.wav").Where(a => a.Contains(".m4a") || a.Contains(".wav")), a => Assert.StartsWith("file:", a));
    }

    [Fact]
    public void Sound_that_decodes_to_more_than_the_cap_is_refused_and_leaves_nothing_behind()
    {
        Assert.Equal(3 * 3600, DecodedAudio.MaxSeconds);
        Assert.Equal(2L * 1024 * 1024 * 1024, DecodedAudio.MaxBytes);
        DecodedAudio.CheckSize(DecodedAudio.MaxBytes, 0);
        DecodedAudio.CheckSize(176400L * DecodedAudio.MaxSeconds, 176400); // three hours of CD sound
        Assert.Contains("too long", Assert.Throws<InvalidDataException>(() => DecodedAudio.CheckSize(DecodedAudio.MaxBytes + 1, 0)).Message);
        Assert.Throws<InvalidDataException>(() => DecodedAudio.CheckSize(8000L * DecodedAudio.MaxSeconds + 1, 8000)); // 3 h of a small format

        // A decoder that lets more through than is kept (ffmpeg stops only at the limits it is given).
        string song = Song("song.m4a"), cache = Path.Combine(_root, "cache");
        var e = Assert.Throws<InvalidDataException>(() =>
            DecodedAudio.EnsureWav(new FakeDecoder(), song, HashOf(song), cache, ct: TestContext.Current.CancellationToken, maxBytes: 10000));
        Assert.Contains("too long", e.Message);
        Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public void Parts_left_behind_by_a_killed_decode_are_deleted_after_an_hour()
    {
        string song = Song("song.m4a"), cache = Path.Combine(_root, "cache");
        Directory.CreateDirectory(cache);
        string stale = Path.Combine(cache, "aa.wav.1.part"), fresh = Path.Combine(cache, "bb.wav.2.part"); // the second is being written by another load
        File.WriteAllBytes(stale, [1]);
        File.WriteAllBytes(fresh, [1]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        DecodedAudio.EnsureWav(new FakeDecoder(), song, HashOf(song), cache, ct: TestContext.Current.CancellationToken);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void What_ffmpeg_says_is_read_to_the_end_but_only_the_start_is_kept()
    {
        var reader = new StringReader(new string('x', FfmpegAudioDecoder.MaxErrorChars) + new string('y', 300_000));

        string kept = FfmpegAudioDecoder.ReadCapped(reader);

        Assert.Equal(FfmpegAudioDecoder.MaxErrorChars, kept.Length);
        Assert.DoesNotContain('y', kept);
        Assert.Equal(-1, reader.Read()); // all of it was read: the program is not left blocked on a full pipe
        Assert.Equal("short", FfmpegAudioDecoder.ReadCapped(new StringReader("short")));
    }

    [Fact]
    public void Without_ffmpeg_the_message_says_what_to_install()
    {
        var e = Assert.Throws<InvalidOperationException>(() =>
            new FfmpegAudioDecoder("no-such-ffmpeg-" + Guid.NewGuid().ToString("N")).Decode(Song("song.m4a"), Path.Combine(_root, "out.wav"), null, TestContext.Current.CancellationToken));
        Assert.Contains("was not found", e.Message);
        Assert.Contains("sudo apt install ffmpeg", e.Message);
    }

    /// <summary>The real thing on Windows: an AAC .m4a made by Media Foundation, decoded back to a WAV that holds the
    /// tone that went in. Skipped where Media Foundation or its AAC encoder is missing.</summary>
    [Fact]
    public void Media_Foundation_decodes_a_real_m4a()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Media Foundation is Windows only.");
            return;
        }
        string m4a = Path.Combine(_root, "tone.m4a"), wav = Path.Combine(_root, "tone.wav");
        const int rate = 44100, seconds = 2;
        try
        {
            // A 440 Hz tone, 16-bit stereo.
            var pcm = new byte[rate * seconds * 4];
            for (int i = 0; i < rate * seconds; i++)
            {
                short s = (short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 12000);
                BitConverter.TryWriteBytes(pcm.AsSpan(i * 4), s);
                BitConverter.TryWriteBytes(pcm.AsSpan(i * 4 + 2), s);
            }
            NAudio.MediaFoundation.MediaFoundationApi.Startup();
            using var source = new NAudio.Wave.RawSourceWaveStream(new MemoryStream(pcm), new NAudio.Wave.WaveFormat(rate, 16, 2));
            NAudio.Wave.MediaFoundationEncoder.EncodeToAac(source, m4a, 128000);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or DllNotFoundException or ArgumentException)
        {
            Assert.Skip("No AAC encoder here to make the test file: " + e.Message);
        }
        Assert.True(new FileInfo(m4a).Length > 1000);

        var progress = new List<double>();
        new LightShow.App.Desktop.Platform.MediaFoundationAudioDecoder().Decode(m4a, wav, progress.Add, TestContext.Current.CancellationToken);

        byte[] bytes = File.ReadAllBytes(wav);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(rate, BitConverter.ToInt32(bytes, 24));
        Assert.Equal(2, BitConverter.ToInt16(bytes, 22));
        Assert.Equal(16, BitConverter.ToInt16(bytes, 34));
        int data = bytes.AsSpan().IndexOf("data"u8) + 8;
        double length = (bytes.Length - data) / 4.0 / rate;
        Assert.InRange(length, seconds - 0.1, seconds + 0.2); // AAC pads a few frames
        // The tone is in it: loud in the middle, and about 440 zero crossings upward per second.
        int from = data + rate * 4 / 2, ups = 0;
        short peak = 0, before = 0;
        for (int i = 0; i < rate; i++)
        {
            short s = BitConverter.ToInt16(bytes, from + i * 4);
            peak = Math.Max(peak, Math.Abs(s));
            if (before < 0 && s >= 0) ups++;
            before = s;
        }
        Assert.InRange(peak, 9000, 15000);
        Assert.InRange(ups, 435, 445);
        Assert.NotEmpty(progress);
        Assert.All(progress, p => Assert.InRange(p, 0, 1));

        // The player reads that WAV: what the Music screen analyses and plays.
        try
        {
            using var player = new SoundFlowAudioPlayer();
            using var file = File.OpenRead(wav);
            var (mono, monoRate) = player.DecodeMono(file, null, TestContext.Current.CancellationToken);
            Assert.InRange(mono.Length / (double)monoRate, seconds - 0.1, seconds + 0.2); // in the player's own rate
            Assert.InRange(mono.Skip(monoRate / 2).Take(monoRate).Max(), 0.25f, 0.5f); // 12000 of 32768
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException) { /* no miniaudio for this machine */ }

        // And cancelling stops it.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool stopped = false;
        try { new LightShow.App.Desktop.Platform.MediaFoundationAudioDecoder().Decode(m4a, wav + "2", null, cts.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Assert.True(stopped);
    }

    private int Rendered { get { lock (_frames) return _frames.Count; } }

    [Theory]
    [InlineData(@"\\192.0.2.1\share\song.mp3")]
    [InlineData("//192.0.2.1/share/song.mp3")]
    public async Task Music_on_a_network_share_is_not_opened(string path)
    {
        var vm = Music();

        await vm.LoadAsync(path); // e.g. the music path of a show that came from somewhere else

        Assert.Contains("network share is not opened", vm.Status);
        Assert.Null(vm.FilePath);
        Assert.Equal(0, _player.Decodes);
        Assert.False(vm.IsBusy);
    }

    /// <summary>Lets the engine render one more frame and returns its first LED.</summary>
    private async Task<Rgb> NextFrame()
    {
        int before = Rendered;
        var sw = Stopwatch.StartNew();
        while (Rendered == before)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "No frame was rendered.");
            _time.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        lock (_frames) return _frames[^1][0];
    }

    [Fact]
    public async Task The_analysis_is_kept_so_a_second_load_does_not_analyse_again()
    {
        var music = Music();
        await music.LoadAsync(_song);
        Assert.NotNull(music.Analysis);
        Assert.False(music.IsBusy);
        Assert.Equal(1, _player.Decodes);
        Assert.Single(Directory.GetFiles(_workspace.MusicFolder, "*.analysis.json"));

        await music.LoadAsync(_song);
        var again = Music(); // as after a restart
        await again.LoadAsync(_song);
        Assert.Equal(1, _player.Decodes);
        Assert.Equal(music.Analysis!.Beats, again.Analysis!.Beats);

        File.WriteAllBytes(_song, [4, 5, 6]); // other content: another analysis
        await again.LoadAsync(_song);
        Assert.Equal(2, _player.Decodes);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_reported_and_nothing_is_loaded()
    {
        var music = Music();
        await music.LoadAsync(Path.Combine(_root, "missing.mp3"));
        Assert.Null(music.Analysis);
        Assert.False(music.IsBusy);
        Assert.Contains("missing.mp3", music.Status);
    }

    [Fact]
    public async Task Every_beat_counts_once_at_15_frames_per_second()
    {
        var music = Music();
        await music.LoadAsync(_song);
        var beats = music.Analysis!.Beats;
        Assert.True(beats.Length >= 10, $"The analyser found {beats.Length} beats in the click track.");

        music.PlayPauseCommand.Execute(null);
        int flagged = 0; // what looking at MusicFrame.Beat alone would have caught
        for (int frame = 1; frame / 15.0 <= 10; frame++)
        {
            _player.PositionSeconds = frame / 15.0;
            music.Tick();
            if (music.Analysis.At(music.Position).Beat) flagged++;
        }
        Assert.Equal(beats.Length, music.BeatCount);
        Assert.True(flagged < beats.Length, "The test should step over beats.");

        music.SeekCommand.Execute(2.0); // going back does not count the beats again until they are played again
        music.Tick();
        Assert.Equal(beats.Length, music.BeatCount);
    }

    [Fact]
    public void Warnings_stay_within_120_characters_with_long_names()
    {
        string first = new('A', 60), second = new('B', 60);
        _settings.AudioLatencyMs[first] = 40;
        _settings.LastCalibratedAudioDevice = first;
        _player.SwitchTo(second);
        var calibration = Calibration();
        calibration.RefreshDevice();
        Assert.NotNull(calibration.Hint);
        Assert.True(calibration.Hint!.Length <= 120 && !calibration.Hint.Contains('\n'), calibration.Hint);
        Assert.Contains("is not calibrated: using the 40 ms of", calibration.Hint);
    }

    [Fact]
    public void The_offset_is_saved_for_each_output_device()
    {
        var calibration = Calibration();
        calibration.RefreshDevice();
        Assert.Equal("Speakers", calibration.DeviceName);
        Assert.NotNull(calibration.Hint); // never calibrated
        calibration.OffsetMs = 120;
        calibration.SaveCommand.Execute(null);
        Assert.Null(calibration.Hint);

        _player.SwitchTo("Bluetooth box");
        calibration.OffsetMs = -80;
        calibration.SaveCommand.Execute(null);

        var saved = _workspace.LoadSettings();
        Assert.Equal(120, saved.AudioLatencyMs["Speakers"]);
        Assert.Equal(-80, saved.AudioLatencyMs["Bluetooth box"]);
        Assert.Equal("Bluetooth box", saved.LastCalibratedAudioDevice);
    }

    [Fact]
    public void The_offset_stays_within_half_a_second_and_applies_at_once()
    {
        var calibration = Calibration();
        calibration.OffsetMs = 250;
        Assert.Equal(0.25, _engine.LatencySeconds);
        calibration.OffsetMs = -900;
        Assert.Equal(-500, calibration.OffsetMs);
        Assert.Equal(-0.5, _engine.LatencySeconds);
    }

    [Fact]
    public async Task A_device_change_mid_show_switches_to_that_devices_offset()
    {
        _settings.AudioLatencyMs["Speakers"] = 40;
        _settings.AudioLatencyMs["Bluetooth box"] = 210;
        _settings.LastCalibratedAudioDevice = "Bluetooth box";
        var calibration = Calibration();
        var timeline = Timeline(Music(calibration));
        await timeline.LoadMusicAsync(_song);
        await timeline.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(timeline.IsOutputOn && timeline.IsPlaying, timeline.Status);
        Assert.True(_engine.IsRunning);
        Assert.Equal(0.04, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);
        await NextFrame();

        _player.SwitchTo("Bluetooth box"); // connected while the show plays
        Assert.Equal(210, calibration.OffsetMs);
        Assert.Equal(0.21, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);

        _player.SwitchTo("Car radio"); // never calibrated: the value calibrated last, and a hint
        Assert.Equal("Car radio", calibration.DeviceName);
        Assert.Equal(210, calibration.OffsetMs);
        Assert.Equal(0.21, _engine.LatencySeconds);
        Assert.Contains("Car radio", calibration.Hint);
        Assert.Contains("Bluetooth box", calibration.Hint);

        _player.SwitchTo("Speakers");
        Assert.Equal(0.04, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);

        await timeline.LeaveAsync(); // leaving pauses the music and switches the lights off
        Assert.False(_engine.IsRunning);
        Assert.False(_player.IsPlaying);
        Assert.False(timeline.IsOutputOn);
    }

    [Fact]
    public async Task A_show_with_several_timelines_plays_the_one_that_is_picked()
    {
        Timeline Of(string name, Rgb color) => new()
        {
            Name = name, Length = 60, Tracks = [new Track { Clips = [new Clip { Duration = 60, Content = new Solid { Color = color } }] }],
        };
        _workspace.SaveShow("Xmas", new Show { Timelines = [Of("Intro", new Rgb(1, 0, 0)), Of("Finale", new Rgb(0, 0, 1))] });
        var document = new ShowDocument(_workspace, new FakeTimeProvider(), a => a());
        document.Open("Xmas");
        var timeline = Timeline(Music(), document);
        Assert.Equal(["Intro", "Finale"], timeline.Timelines.Select(t => t.Name));
        Assert.Equal("Intro", timeline.SelectedTimeline!.Name); // the first one unless another is picked

        timeline.SelectedTimeline = timeline.Timelines.Single(t => t.Name == "Finale");
        await timeline.LoadMusicAsync(_song);
        await timeline.PlayPauseCommand.ExecuteAsync(null);
        Assert.True(timeline.IsOutputOn && timeline.IsPlaying, timeline.Status);
        await NextFrame();
        lock (_frames) Assert.Equal(new Rgb(0, 0, 1), _frames[^1][0]);
        await timeline.LeaveAsync();
    }

    [Fact]
    public async Task Two_loads_of_one_song_at_the_same_time_both_end_with_its_analysis()
    {
        MusicViewModel a = Music(), b = Music();
        await Task.WhenAll(a.LoadAsync(_song), b.LoadAsync(_song));
        Assert.NotNull(a.Analysis);
        Assert.NotNull(b.Analysis);
        Assert.Single(Directory.GetFiles(_workspace.MusicFolder, "*.analysis.json"));
    }

    [Fact]
    public async Task The_calibration_blinks_the_lights_with_the_beeps_shifted_by_the_offset()
    {
        var calibration = Calibration();
        var inst = _workspace.LoadInstallation("tree");
        await calibration.StartAsync(inst);
        Assert.True(calibration.IsRunning, calibration.Status);
        Assert.True(_player.IsPlaying);
        Assert.True(_player.Loop);

        _player.PositionSeconds = 0.1; // after the high beep
        Assert.Equal(Rgb.White, await NextFrame());
        _player.PositionSeconds = 0.6; // after the low beep
        Assert.Equal(Rgb.Black, await NextFrame());

        calibration.OffsetMs = 200; // the lights 200 ms later: 0.6 s shows what belongs to 0.4 s
        Assert.Equal(Rgb.White, await NextFrame());
        calibration.OffsetMs = -200; // earlier: 0.4 s shows what belongs to 0.6 s
        _player.PositionSeconds = 0.4;
        Assert.Equal(Rgb.Black, await NextFrame());
        _player.PositionSeconds = 0.05; // the loop wrapped; 200 ms later: before the high beep still dark
        calibration.OffsetMs = 200;
        Assert.Equal(Rgb.Black, await NextFrame());

        await calibration.StopAsync();
        Assert.False(calibration.IsRunning);
        Assert.False(_player.IsPlaying);
        Assert.False(_engine.IsRunning);
    }

    [Fact]
    public async Task The_calibration_says_when_the_music_volume_is_zero()
    {
        var calibration = Calibration();
        var inst = _workspace.LoadInstallation("tree");
        await calibration.StartAsync(inst);
        Assert.DoesNotContain("volume", calibration.Status);
        await calibration.StopAsync();

        _player.Volume = 0;
        await calibration.StartAsync(inst);
        Assert.True(calibration.IsRunning, calibration.Status);
        Assert.Contains("volume is at 0 %", calibration.Status);
        await calibration.StopAsync();
    }

    [Fact]
    public async Task After_the_calibration_the_song_is_back_in_the_player()
    {
        var music = Music();
        await music.LoadAsync(_song);
        int loads = _player.Loads;

        await music.ToggleCalibrationCommand.ExecuteAsync("tree");
        Assert.True(music.Calibration.IsRunning, music.Calibration.Status);
        Assert.True(_player.Loop);
        await music.ToggleCalibrationCommand.ExecuteAsync("tree");

        Assert.False(music.Calibration.IsRunning);
        Assert.False(_engine.IsRunning);
        Assert.Equal(loads + 2, _player.Loads); // the beeps, then the song again
        Assert.False(_player.Loop);
    }

    [Fact]
    public void The_beeps_are_one_period_of_wav_with_a_beep_in_each_half()
    {
        byte[] wav = CalibrationViewModel.BeepWav();
        Assert.Equal(44 + 44100 * 2, wav.Length);
        short At(double seconds) => BitConverter.ToInt16(wav, 44 + 2 * (int)(seconds * 44100));
        Assert.Contains(Enumerable.Range(0, 100), i => Math.Abs(At(0.02 + i * 0.0001)) > 5000);
        Assert.Contains(Enumerable.Range(0, 100), i => Math.Abs(At(0.52 + i * 0.0001)) > 5000);
        Assert.Equal(0, At(0.3));
        Assert.Equal(0, At(0.8));
        Assert.True(CalibrationViewModel.LightsOn(0.2) && !CalibrationViewModel.LightsOn(0.7) && !CalibrationViewModel.LightsOn(-0.2));
    }

    /// <summary>Content that breaks off after some bytes, as a picked file whose app goes away.</summary>
    private sealed class BreaksOff(int after) : Stream
    {
        private int _given;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_given >= after) throw new IOException("the content went away");
            int n = Math.Min(count, after - _given);
            _given += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_music_copy_that_fails_half_way_leaves_no_file()
    {
        await Assert.ThrowsAsync<IOException>(() => StorageFilePicker.CopyMusicAsync(new BreaksOff(1 << 20), _workspace.MusicFolder, "song.mp3"));

        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder));
    }

    [Fact]
    public async Task A_music_file_over_the_cap_is_refused_and_leaves_no_file()
    {
        var e = await Assert.ThrowsAsync<InvalidDataException>(() =>
            StorageFilePicker.CopyMusicAsync(new MemoryStream(new byte[2 << 20]), _workspace.MusicFolder, "song.mp3", maxBytes: 1 << 20));

        Assert.Equal("'song.mp3' is larger than 1 MB.", e.Message);
        Assert.Empty(Directory.GetFiles(_workspace.MusicFolder));
    }

    [Fact]
    public async Task A_music_copy_gets_a_free_name_and_the_whole_content()
    {
        byte[] content = [.. Enumerable.Range(0, 200_000).Select(i => (byte)i)];

        string first = await StorageFilePicker.CopyMusicAsync(new MemoryStream(content), _workspace.MusicFolder, "song.mp3", maxBytes: content.Length);
        string second = await StorageFilePicker.CopyMusicAsync(new MemoryStream([1, 2]), _workspace.MusicFolder, "song.mp3");

        Assert.Equal(Path.Combine(_workspace.MusicFolder, "song.mp3"), first);
        Assert.Equal(Path.Combine(_workspace.MusicFolder, "song (2).mp3"), second);
        Assert.Equal(content, File.ReadAllBytes(first));
        Assert.Equal(new[] { first, second }.Order(), Directory.GetFiles(_workspace.MusicFolder).Order()); // no .part left
    }

    [Fact]
    public async Task A_copied_music_name_stays_within_128_characters_even_with_a_very_long_extension()
    {
        string path = await StorageFilePicker.CopyMusicAsync(new MemoryStream([1]), _workspace.MusicFolder, "song." + new string('x', 200));
        string again = await StorageFilePicker.CopyMusicAsync(new MemoryStream([1]), _workspace.MusicFolder, "song." + new string('x', 200));

        Assert.True(Path.GetFileName(path).Length <= 128);
        Assert.True(Path.GetFileName(again).Length <= 128);
        Assert.NotEqual(path, again);
    }

    [Fact]
    public void A_calibration_is_not_saved_over_a_settings_file_from_a_newer_release()
    {
        File.WriteAllText(_workspace.SettingsPath, "{\"Version\":2}");
        var settings = new SettingsService(_workspace, new StartupInfo()).Settings;
        var vm = new CalibrationViewModel(_workspace, settings, _player, _engine, a => a());

        vm.OffsetMs = 120;
        vm.SaveCommand.Execute(null);

        Assert.Equal("{\"Version\":2}", File.ReadAllText(_workspace.SettingsPath));
        Assert.Contains("newer", vm.Status);
        Assert.Equal(120, settings.AudioLatencyMs["Speakers"]); // it holds until the app closes
    }
}
