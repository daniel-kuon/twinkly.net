using System.Numerics;
using LightShow.Core;

namespace LightShow.Core.Tests;

public class InstallationTests
{
    private static readonly DeviceInfo A = new("a", "twinkly", "192.168.1.10", "Tree A", 3, ColorFormat.Rgb);
    private static readonly DeviceInfo B = new("b", "twinkly", "192.168.1.11", "Tree B", 2, ColorFormat.Aww);

    [Fact]
    public void CreateUnscanned_ListsLedsInChainOrder()
    {
        var inst = Installation.CreateUnscanned([A, B]);
        Assert.Equal([A, B], inst.Devices);
        Assert.Equal(
            [new LedRef("a", 0), new LedRef("a", 1), new LedRef("a", 2), new LedRef("b", 0), new LedRef("b", 1)],
            inst.Leds.Select(l => l.Ref));
        Assert.Equal(2.0f, inst.Height);
        Assert.Equal(ScanMode.Tree3D, inst.Mode);
    }

    [Fact]
    public void Installation_RoundTrip()
    {
        var inst = Installation.CreateUnscanned([A, B]);
        inst.Mode = ScanMode.Wall2D;
        inst.Height = 1.5f;
        inst.Leds[1].Position = new Vector3(0.1f, 1.2f, -0.3f);
        inst.Leds[1].Status = LedStatus.Measured;
        inst.Leds[1].Confidence = 0.9f;
        inst.Leds[1].Observations = 4;
        inst.Leds[4].Status = LedStatus.Interpolated;

        var path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            InstallationStore.Save(inst, path);
            var loaded = InstallationStore.Load(path);

            Assert.Equal(inst.Devices, loaded.Devices);
            Assert.Equal(ScanMode.Wall2D, loaded.Mode);
            Assert.Equal(1.5f, loaded.Height);
            Assert.Equal(inst.Leds.Count, loaded.Leds.Count);
            for (int i = 0; i < inst.Leds.Count; i++)
            {
                Assert.Equal(inst.Leds[i].Ref, loaded.Leds[i].Ref);
                Assert.Equal(inst.Leds[i].Position, loaded.Leds[i].Position);
                Assert.Equal(inst.Leds[i].Status, loaded.Leds[i].Status);
                Assert.Equal(inst.Leds[i].Confidence, loaded.Leds[i].Confidence);
                Assert.Equal(inst.Leds[i].Observations, loaded.Leds[i].Observations);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NeedsRescan_RoundTrips_AndIsFalseInOlderFiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            Assert.False(new Installation().NeedsRescan);
            InstallationStore.Save(new Installation { NeedsRescan = true }, path);
            Assert.True(InstallationStore.Load(path).NeedsRescan);

            File.WriteAllText(path, "{\"Version\":1,\"Name\":\"old\",\"Devices\":[],\"Leds\":[]}");
            Assert.False(InstallationStore.Load(path).NeedsRescan);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Store_WritesVersionAndLeavesNoTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "old content that must be replaced");
            InstallationStore.Save(new Installation(), path);
            Assert.Contains("\"Version\": 1", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));

            File.WriteAllText(path, "{ \"Height\": 1.25 }"); // a file from before versions existed
            var loaded = InstallationStore.Load(path);
            Assert.Equal(1, loaded.Version);
            Assert.Equal(1.25f, loaded.Height);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class CalibrationStoreTests
{
    [Fact]
    public void Calibration_RoundTrips_AndIsOptional()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            var inst = new Installation { Calibration = new ScanCalibration(987.5, -0.03, 1280, 720, 8) };
            InstallationStore.Save(inst, path);
            Assert.Equal(inst.Calibration, InstallationStore.Load(path).Calibration);

            InstallationStore.Save(new Installation(), path);
            Assert.Null(InstallationStore.Load(path).Calibration);

            File.WriteAllText(path, "{ \"Height\": 1.25 }"); // saved before calibrations existed
            Assert.Null(InstallationStore.Load(path).Calibration);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class StoreRobustnessTests
{
    private static void WithFile(Action<string> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try { test(Path.Combine(dir, "installation.json")); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Save_LeavesOnlyTheFile() => WithFile(path =>
    {
        InstallationStore.Save(new Installation(), path);
        InstallationStore.Save(new Installation { Height = 3 }, path);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal(3f, InstallationStore.Load(path).Height);
    });

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{ \"Leds\": 5 }")]
    [InlineData("{ \"Mode\": \"Sideways\" }")]
    [InlineData("null")]
    [InlineData("")]
    public void Load_UnreadableFile_ThrowsInvalidData(string content) => WithFile(path =>
    {
        File.WriteAllText(path, content);
        var e = Assert.Throws<InvalidDataException>(() => InstallationStore.Load(path));
        Assert.Contains(path, e.Message);
    });

    [Fact]
    public void Load_NewerVersion_ThrowsInvalidData() => WithFile(path =>
    {
        File.WriteAllText(path, "{ \"Version\": 2, \"Height\": 1.25 }");
        var e = Assert.Throws<InvalidDataException>(() => InstallationStore.Load(path));
        Assert.Contains("version 2", e.Message);
    });

    [Fact]
    public void AtomicFile_FailedWrite_KeepsTheOldFileAndNoLeftovers() => WithFile(path =>
    {
        AtomicFile.WriteAllText(path, "old");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) // the swap cannot replace an open file
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    });

    [Theory]
    [InlineData("{ \"Leds\": null }")]
    [InlineData("{ \"Devices\": null }")]
    public void Load_refuses_null_lists(string content) => WithFile(path =>
    {
        File.WriteAllText(path, content);
        var e = Assert.Throws<InvalidDataException>(() => InstallationStore.Load(path));
        Assert.Contains(path, e.Message);
    });
}
