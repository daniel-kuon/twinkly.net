using Avalonia;
using Avalonia.Controls;

namespace LightShow.App.Controls;

/// <summary>Sections (<see cref="Expander"/>s) with a <c>Key</c> start open (those in <see cref="ClosedAtFirst"/> closed)
/// and stay as the user left them, by key, until the app closes: the next panel with a section of that key shows it the same way.</summary>
public static class SectionMemory
{
    private static readonly Dictionary<string, bool> Open = [];
    /// <summary>Sections that are rarely needed: they start closed.</summary>
    private static readonly HashSet<string> ClosedAtFirst = ["Scenes", "ClipGroups", "ScanMore"];

    public static readonly AttachedProperty<string?> KeyProperty =
        AvaloniaProperty.RegisterAttached<Expander, string?>("Key", typeof(SectionMemory));

    static SectionMemory()
    {
        KeyProperty.Changed.AddClassHandler<Expander>((section, _) =>
        {
            if (GetKey(section) is { } key) section.IsExpanded = Open.GetValueOrDefault(key, !ClosedAtFirst.Contains(key));
        });
        Expander.IsExpandedProperty.Changed.AddClassHandler<Expander>((section, _) =>
        {
            if (GetKey(section) is { } key) Open[key] = section.IsExpanded;
        });
    }

    /// <summary>Whether the user left what has that key open; null if it was not touched yet.</summary>
    public static bool? IsOpen(string key) => Open.TryGetValue(key, out bool open) ? open : null;
    public static void Remember(string key, bool open) => Open[key] = open;

    public static string? GetKey(Expander section) => section.GetValue(KeyProperty);
    public static void SetKey(Expander section, string? value) => section.SetValue(KeyProperty, value);

    /// <summary>Every section is as at first again (tests).</summary>
    public static void Forget() => Open.Clear();
}
