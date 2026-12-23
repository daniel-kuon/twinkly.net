using System.Text.Json;

namespace LightShow.Core;

/// <summary>The file was saved by a newer release. It is not damaged: it is kept as it is, never moved aside or
/// written over. Thrown inside an <see cref="InvalidDataException"/> (which is sealed, and is what every reader of
/// a file catches): ask <see cref="FileVersion.IsNewer"/>.</summary>
public sealed class NewerReleaseException(string message) : Exception(message);

/// <summary>Tells a file of a newer release from a damaged one, before the file is read for good (a newer file may
/// hold values this release cannot read at all).</summary>
public static class FileVersion
{
    /// <summary>Looks only at the top-level <c>Version</c> property (in any case). Text that is no JSON object, or
    /// has no such number, passes: reading it says what is wrong with it.</summary>
    /// <param name="current">The newest version this release reads.</param>
    /// <param name="kind">What the file is, for the message: "settings", "device registry".</param>
    /// <exception cref="InvalidDataException">The version is above <paramref name="current"/>; <see cref="IsNewer"/>
    /// is true for it.</exception>
    public static void ThrowIfNewer(string json, int current, string path, string kind)
    {
        string? version = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Name.Equals("Version", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number
                    && p.Value.TryGetDouble(out double v) && v > current)
                    version = NetText.OneLine(p.Value.GetRawText(), 20);
        }
        catch (JsonException) { return; }

        if (version != null)
        {
            string message = $"'{path}' is {kind} version {version}; this program reads up to version {current}. Update the program to open it.";
            throw new InvalidDataException(message, new NewerReleaseException(message));
        }
    }

    /// <summary>Whether the file could not be read because a newer release saved it (and not because it is damaged).</summary>
    public static bool IsNewer(Exception e) => e.InnerException is NewerReleaseException;
}
