using System.Collections.ObjectModel;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>One effect in the list.</summary>
/// <param name="FamilyHeader">The family's name on the first effect of each family shown, else null.</param>
public sealed record EffectLibraryItem(EffectInfo Info, string? FamilyHeader)
{
    public string Name => Info.DisplayName;
    public string Description => Info.Description;
}

/// <summary>The effect list of the Effects and Timeline screens: every built-in effect by family, with its description
/// and a live demo, narrowed by a search text.</summary>
/// <param name="picked">Called with the effect that was selected in the list.</param>
/// <param name="activated">Called with the effect that was double-clicked: add it.</param>
public sealed partial class EffectLibraryViewModel(Action<EffectInfo> picked, Action<EffectInfo> activated) : ObservableObject
{
    /// <summary>What a dragged list entry carries to the timeline lanes.</summary>
    public static readonly DataFormat<EffectInfo> DragFormat = DataFormat.CreateInProcessFormat<EffectInfo>("lightshow-effect");

    private EffectInfo? _current;

    /// <summary>The effects that match <see cref="Search"/>, family by family.</summary>
    public ObservableCollection<EffectLibraryItem> Items { get; } = [.. Matching("")];

    /// <summary>Shows only effects whose name, family or description contains this text.</summary>
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial EffectLibraryItem? Selected { get; set; }

    private static IEnumerable<EffectLibraryItem> Matching(string search)
    {
        string? family = null;
        foreach (var info in EffectRegistry.All)
        {
            if (!new[] { info.DisplayName, info.Family, info.Description }.Any(text => text.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            yield return new EffectLibraryItem(info, info.Family == family ? null : info.Family);
            family = info.Family;
        }
    }

    partial void OnSearchChanged(string value)
    {
        Items.Clear(); // the list drops its selection; the effect picked last stays picked
        foreach (var item in Matching(value ?? "")) Items.Add(item);
        Selected = Items.FirstOrDefault(i => i.Info == _current);
    }

    partial void OnSelectedChanged(EffectLibraryItem? value)
    {
        if (value == null || value.Info == _current) return;
        _current = value.Info;
        picked(value.Info);
    }

    /// <summary>Marks that effect as the selected one (if the search shows it).</summary>
    public void Show(EffectInfo info)
    {
        _current = info;
        Selected = Items.FirstOrDefault(i => i.Info == info);
    }

    /// <summary>The entry was double-clicked.</summary>
    public void Activate(EffectLibraryItem item) => activated(item.Info);
}
