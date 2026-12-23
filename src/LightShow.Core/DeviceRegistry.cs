using System.Text.Json.Serialization;

namespace LightShow.Core;

/// <summary>Every controller the user has added or discovered, across all installations.</summary>
public sealed class DeviceRegistry
{
    /// <summary>File format version, for migrating files saved by older releases. Files without it count as 1.</summary>
    public int Version = CurrentVersion;
    /// <summary>The newest file format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<DeviceInfo> Devices { get; } = new();

    /// <summary>Adds the device, or replaces the one with the same id (in place). A device found again without a name
    /// (empty <see cref="DeviceInfo.Name"/>) keeps the name the user gave it.</summary>
    public void AddOrUpdate(DeviceInfo d)
    {
        int i = Devices.FindIndex(x => x.Id == d.Id);
        if (i < 0) Devices.Add(d);
        else Devices[i] = string.IsNullOrEmpty(d.Name) ? d with { Name = Devices[i].Name } : d;
    }

    public bool Remove(string id) => Devices.RemoveAll(d => d.Id == id) > 0;

    public DeviceInfo? Find(string id) => Devices.Find(d => d.Id == id);
}
