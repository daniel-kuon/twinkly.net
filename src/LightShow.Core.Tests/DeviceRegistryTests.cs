using LightShow.Core;

namespace LightShow.Core.Tests;

public class DeviceRegistryTests
{
    private static readonly DeviceInfo A = new("a", "twinkly", "192.168.1.10", "Tree A", 3, ColorFormat.Rgb);
    private static readonly DeviceInfo B = new("b", "twinkly", "192.168.1.11", "Tree B", 2, ColorFormat.Aww);

    private static void WithFile(Action<string> test)
    {
        var path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try { test(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Registry_AddOrUpdate_KeepsUserName()
    {
        var r = new DeviceRegistry();
        r.AddOrUpdate(A);
        r.AddOrUpdate(B);
        r.AddOrUpdate(A with { Name = "", Address = "192.168.1.99", PixelCount = 5 }); // rediscovered, no name known

        Assert.Equal(2, r.Devices.Count);
        Assert.Equal(A with { Address = "192.168.1.99", PixelCount = 5 }, r.Find("a"));
        Assert.Equal(["a", "b"], r.Devices.Select(d => d.Id)); // an update keeps the device's place

        r.AddOrUpdate(A with { Name = "Renamed" });
        Assert.Equal("Renamed", r.Find("a")!.Name);
    }

    [Fact]
    public void Registry_Remove()
    {
        var r = new DeviceRegistry();
        r.AddOrUpdate(A);
        r.AddOrUpdate(B);

        Assert.True(r.Remove("a"));
        Assert.False(r.Remove("a"));
        Assert.Null(r.Find("a"));
        Assert.Equal([B], r.Devices);
    }

    [Fact]
    public void RegistryStore_RoundTrip_AndRejectsNewerVersion() => WithFile(path =>
    {
        var r = new DeviceRegistry();
        r.AddOrUpdate(A);
        r.AddOrUpdate(B);
        DeviceRegistryStore.Save(r, path);
        Assert.Contains("\"Version\": 1", File.ReadAllText(path));
        Assert.Equal([A, B], DeviceRegistryStore.Load(path).Devices);

        File.WriteAllText(path, "{ \"Version\": 2, \"Devices\": [] }");
        var e = Assert.Throws<InvalidDataException>(() => DeviceRegistryStore.Load(path));
        Assert.Contains("version 2", e.Message);

        foreach (var broken in new[] { "not json", "null", "", "{ \"Devices\": 5 }" })
        {
            File.WriteAllText(path, broken);
            Assert.Contains(path, Assert.Throws<InvalidDataException>(() => DeviceRegistryStore.Load(path)).Message);
        }
    });

    [Fact]
    public void Installation_RoundTrip_NameAndGroups() => WithFile(path =>
    {
        Assert.Equal("Installation", new Installation().Name);

        var inst = Installation.CreateUnscanned([A, B]);
        inst.Name = "Christmas tree";
        inst.DeviceGroups["left side"] = ["a"];
        inst.DeviceGroups["all"] = ["a", "b"];
        InstallationStore.Save(inst, path);
        var loaded = InstallationStore.Load(path);

        Assert.Equal("Christmas tree", loaded.Name);
        Assert.Equal(["all", "left side"], loaded.DeviceGroups.Keys.Order());
        Assert.Equal(["a"], loaded.DeviceGroups["left side"]);
        Assert.Equal(["a", "b"], loaded.DeviceGroups["all"]);

        File.WriteAllText(path, "{ \"Height\": 1.25 }"); // saved before names and groups existed
        loaded = InstallationStore.Load(path);
        Assert.Equal("Installation", loaded.Name);
        Assert.Empty(loaded.DeviceGroups);
    });
}
