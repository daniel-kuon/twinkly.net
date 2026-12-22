using Avalonia;
using Avalonia.Controls;

namespace LightShow.App.Controls;

/// <summary>Sections (<see cref="Expander"/>s) with a <c>Key</c> start open and stay as the user left them, by key,
/// until the app closes: the next panel with a section of that key shows it the same way.</summary>
public static class SectionMemory
{
    private static readonly Dictionary<string, bool> Open = [];

    public static readonly AttachedProperty<string?> KeyProperty =
        AvaloniaProperty.RegisterAttached<Expander, string?>("Key", typeof(SectionMemory));

    static SectionMemory()
    {
        KeyProperty.Changed.AddClassHandler<Expander>((section, _) =>
        {
            if (GetKey(section) is { } key) section.IsExpanded = Open.GetValueOrDefault(key, true);
        });
        Expander.IsExpandedProperty.Changed.AddClassHandler<Expander>((section, _) =>
        {
            if (GetKey(section) is { } key) Open[key] = section.IsExpanded;
        });
    }

    public static string? GetKey(Expander section) => section.GetValue(KeyProperty);
    public static void SetKey(Expander section, string? value) => section.SetValue(KeyProperty, value);

    /// <summary>Every section is open again (tests).</summary>
    public static void Forget() => Open.Clear();
}
