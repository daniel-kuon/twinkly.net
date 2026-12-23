using Avalonia;
using Avalonia.Controls;

namespace LightShow.App.Pages;

/// <summary>What a <see cref="LayerEditorView"/> shows: everything (a scene's layer, the designer), the track's part of a
/// clip (blending and masks) or the clip's effect.</summary>
public enum EditorPart { All, Track, Effect }

public partial class LayerEditorView : UserControl
{
    public static readonly StyledProperty<EditorPart> PartProperty = AvaloniaProperty.Register<LayerEditorView, EditorPart>(nameof(Part));

    public EditorPart Part
    {
        get => GetValue(PartProperty);
        set => SetValue(PartProperty, value);
    }

    public LayerEditorView()
    {
        InitializeComponent();
        ShowPart();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PartProperty) ShowPart();
    }

    /// <summary>The track's part is headed "Blend and look": its name and its help stand above it, in the Track section.</summary>
    private void ShowPart()
    {
        bool track = Part != EditorPart.Effect, effect = Part != EditorPart.Track;
        EffectTitle.IsVisible = EffectSections.IsVisible = effect;
        LayerSection.IsVisible = MasksSection.IsVisible = track;
        LayerHeading.IsVisible = LayerHelpMark.IsVisible = Part == EditorPart.All;
        LookHeading.IsVisible = Part == EditorPart.Track;
    }
}
