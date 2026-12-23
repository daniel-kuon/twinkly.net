using System.Collections.ObjectModel;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>One effect in the list.</summary>
/// <param name="FamilyHeader">The family's name on the first effect of each family shown, else null.</param>
public sealed record EffectLibraryItem(EffectInfo Info, string? FamilyHeader)
{
    public string Name => Info.DisplayName;
    public string Description => Info.Description;
    public bool IsPreset => PresetLibrary.IsPreset(Info);
    /// <summary>The <see cref="DesignedEffect.Id"/> if this is one of the show's designed effects, else null.</summary>
    public string? DesignId => DesignedEffect.IdOf(Info);
    public bool IsDesign => DesignId != null;
    /// <summary>The show a designed effect's demo renders against; null for the others.</summary>
    public Show? Show { get; init; }
}

/// <summary>The effect list of the Show screen: the show's designed effects ("My effects"), the saved presets, then
/// every built-in effect by family, with its description and a live demo, narrowed by a search text.</summary>
public sealed partial class EffectLibraryViewModel : ObservableObject
{
    /// <summary>What a dragged list entry carries to the timeline lanes.</summary>
    public static readonly DataFormat<EffectInfo> DragFormat = DataFormat.CreateInProcessFormat<EffectInfo>("lightshow-effect");

    private readonly Action<EffectInfo> _picked, _activated;
    private readonly PresetLibrary? _presets;
    private readonly Func<Effect?>? _current;
    private readonly Action<EffectInfo?>? _preview;
    private readonly Func<IEnumerable<DesignedEffect>>? _designs;
    private readonly Func<Show>? _show;
    private string _listedDesigns = ""; // what the list shows of the designs: read again only when that differs
    private Show? _listedShow;          // the show its designed effects' demos render against
    private EffectInfo? _currentInfo, _previewed;
    private EffectInfo? _plain; // the effect picked last that is no designed effect: picked again when a picked design leaves the list
    private bool _refilling;      // the list is being filled again: its selection is not the user's
    private string? _armedDelete; // the preset a first press of Delete asked about

    /// <param name="picked">Called with the effect that was selected in the list.</param>
    /// <param name="activated">Called with the effect that was double-clicked: add it.</param>
    /// <param name="presets">The workspace's presets, listed first; null lists the built-in effects only.</param>
    /// <param name="current">The effect <see cref="SavePresetCommand"/> saves (the selected layer or clip), or null when none is.</param>
    /// <param name="preview">Called with the effect to play on the lights (clicked or selected while the list has the
    /// focus), and with null when that ends (the focus left the list).</param>
    /// <param name="designs">The designed effects to list first; null lists none.</param>
    /// <param name="show">The show the demos of designed effects render against.</param>
    public EffectLibraryViewModel(Action<EffectInfo> picked, Action<EffectInfo> activated, PresetLibrary? presets = null, Func<Effect?>? current = null,
        Action<EffectInfo?>? preview = null, Func<IEnumerable<DesignedEffect>>? designs = null, Func<Show>? show = null)
    {
        (_picked, _activated, _presets, _current, _preview, _designs, _show) = (picked, activated, presets, current, preview, designs, show);
        (_listedDesigns, _listedShow) = (DesignKey(), show?.Invoke());
        Items = [.. Matching("")];
        if (presets != null)
        {
            presets.Changed += Refilter;
            if (presets.LoadError != null) PresetStatus = $"Presets could not be read: {presets.LoadError}";
        }
    }

    /// <summary>How long the effect plays that <see cref="SavePresetCommand"/> saves; its keys stretch with that.</summary>
    public Func<double>? Seconds { get; set; }

    /// <summary>The effects that match <see cref="Search"/>, family by family.</summary>
    public ObservableCollection<EffectLibraryItem> Items { get; }

    /// <summary>Shows only effects whose name, family or description contains this text.</summary>
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DeletePresetCommand))] public partial EffectLibraryItem? Selected { get; set; }

    /// <summary>The name <see cref="SavePresetCommand"/> saves under.</summary>
    [ObservableProperty] public partial string PresetName { get; set; } = "";
    /// <summary>What the last preset command did, or why it did not.</summary>
    [ObservableProperty] public partial string? PresetStatus { get; private set; }
    /// <summary>Presets can be saved from this screen.</summary>
    public bool CanSavePresets => _presets != null && _current != null;

    /// <summary>The list has the keyboard focus (set by the view). Losing it ends the preview.</summary>
    public bool HasFocus
    {
        get;
        set
        {
            field = value;
            if (!value && _previewed != null) Preview(null);
        }
    }

    /// <summary>The entry was clicked: it plays (again) while the list has the focus.</summary>
    public void Click(EffectLibraryItem item)
    {
        if (HasFocus) Preview(item.Info);
    }

    private void Preview(EffectInfo? info)
    {
        _previewed = info;
        _preview?.Invoke(info);
    }

    private IEnumerable<EffectLibraryItem> Matching(string search)
    {
        string? family = null;
        var show = _show?.Invoke();
        foreach (var info in Designs().Select(d => d.ToInfo()).Concat(_presets?.All ?? []).Concat(EffectRegistry.All))
        {
            if (!new[] { info.DisplayName, info.Family, info.Description }.Any(text => text.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            yield return new EffectLibraryItem(info, info.Family == family ? null : info.Family) { Show = DesignedEffect.IdOf(info) == null ? null : show };
            family = info.Family;
        }
    }

    private IEnumerable<DesignedEffect> Designs() => (_designs?.Invoke() ?? []).Where(d => d != null);

    private string DesignKey() => string.Join("\n", Designs().Select(d => $"{d.Id}\t{d.Name}\t{d.Description}"));

    /// <summary>Lists the designed effects again if one was added, removed, renamed or described anew. A design that is
    /// selected stays selected.</summary>
    public void Reload()
    {
        if (DesignKey() != _listedDesigns || !ReferenceEquals(_show?.Invoke(), _listedShow)) Refilter();
    }

    partial void OnSearchChanged(string value) => Refilter();

    private void Refilter()
    {
        // A picked preset that was updated or deleted (on either screen): pick its new settings, or the built-in effect it was based on.
        if (_presets != null && _currentInfo is { } old && PresetLibrary.IsPreset(old) && !_presets.All.Contains(old))
        {
            var now = _presets.All.FirstOrDefault(i => i.TypeName.Equals(old.TypeName, StringComparison.OrdinalIgnoreCase))
                      ?? EffectRegistry.All.First(i => i.Create().GetType() == old.Create().GetType());
            _currentInfo = now;
            _picked(now);
        }
        // A picked designed effect that is no longer listed (removed, or the designer opened): the effect picked before it
        // is the picked one again. Without one the pick stays as it is, and nothing is selected in the list.
        if (_currentInfo is { } design && DesignedEffect.IdOf(design) is { } id && !Designs().Any(d => d.Id == id) && _plain is { } before)
        {
            _currentInfo = before;
            _picked(before);
        }
        (_listedDesigns, _listedShow) = (DesignKey(), _show?.Invoke());
        _refilling = true; // selecting the picked effect again must not play it on the lights
        try
        {
            Items.Clear(); // the list drops its selection; the effect picked last stays picked
            foreach (var item in Matching(Search ?? "")) Items.Add(item);
            // A designed effect's entry is made anew each time: it is found by its type name.
            Selected = Items.FirstOrDefault(i => i.Info == _currentInfo)
                       ?? Items.FirstOrDefault(i => i.IsDesign && i.Info.TypeName == _currentInfo?.TypeName);
        }
        finally { _refilling = false; }
    }

    partial void OnSelectedChanged(EffectLibraryItem? value)
    {
        if (_armedDelete != null) (_armedDelete, PresetStatus) = (null, null); // the question was about another entry
        if (HasFocus && !_refilling && value != null && value.Info != _previewed) Preview(value.Info); // also by the arrow keys; a click got there first
        if (value == null || value.Info == _currentInfo) return;
        _currentInfo = value.Info;
        if (!value.IsDesign) _plain = value.Info;
        if (value.IsPreset) PresetName = value.Name; // saving again updates it
        _picked(value.Info);
    }

    /// <summary>Marks that effect as the selected one (if the search shows it).</summary>
    public void Show(EffectInfo info)
    {
        _currentInfo = info;
        if (DesignedEffect.IdOf(info) == null) _plain = info;
        Selected = Items.FirstOrDefault(i => i.Info == info) ?? Items.FirstOrDefault(i => i.IsDesign && i.Info.TypeName == info.TypeName);
    }

    /// <summary>The entry was double-clicked.</summary>
    public void Activate(EffectLibraryItem item) => _activated(item.Info);

    /// <summary>Saves the selected layer's or clip's effect, with all its settings, as <see cref="PresetName"/>
    /// (replacing a preset of that name).</summary>
    [RelayCommand]
    private void SavePreset()
    {
        if (_presets == null || _current == null) return;
        if (_current() is not { } effect)
        {
            PresetStatus = "Select the layer or clip to save first.";
            return;
        }
        try
        {
            bool replaced = _presets.All.Any(i => i.DisplayName.Equals(PresetName.Trim(), StringComparison.OrdinalIgnoreCase));
            var info = _presets.Save(PresetName, effect, Seconds?.Invoke() ?? 0);
            Show(info);
            _picked(info); // the screen adds the new settings, not the ones of a preset this replaced
            PresetStatus = replaced ? $"Preset '{info.DisplayName}' updated." : $"Saved as preset '{info.DisplayName}'.";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            PresetStatus = e.Message;
        }
    }

    /// <summary>Deletes the selected preset; the first press only asks.</summary>
    [RelayCommand(CanExecute = nameof(CanDeletePreset))]
    private void DeletePreset()
    {
        if (_presets == null || Selected is not { IsPreset: true } item) return;
        if (_armedDelete != item.Name)
        {
            _armedDelete = item.Name;
            PresetStatus = $"Press Delete again to remove the preset '{item.Name}' for good. Clips made from it stay.";
            return;
        }
        _armedDelete = null;
        try
        {
            _presets.Delete(item.Name);
            PresetStatus = $"Preset '{item.Name}' deleted.";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            PresetStatus = e.Message;
        }
    }

    private bool CanDeletePreset() => Selected is { IsPreset: true };
}
