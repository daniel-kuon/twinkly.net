using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace LightShow.App.Pages;

public partial class ShowView : UserControl
{
    public ShowView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        // What belongs to the timeline ends the editing of a scene when it is used.
        foreach (Control area in (Control[])[LanesHost, TimelineBar, ClipGroupsSection])
            area.AddHandler(PointerPressedEvent, (_, _) =>
            {
                if (DataContext is ShowViewModel { IsSceneMode: true } vm) vm.EnterTimelineCommand.Execute(null);
            }, RoutingStrategies.Tunnel);
        // A scene and an effect of one's own have no lanes: an effect is dropped on their layers, or on the lights above.
        foreach (Control area in (Control[])[RightPanel, Lights])
        {
            DragDrop.SetAllowDrop(area, true);
            area.AddHandler(DragDrop.DragOverEvent, (_, e) =>
            {
                e.DragEffects = DataContext is ShowViewModel { IsEffectsMode: true } && e.DataTransfer.Contains(EffectLibraryViewModel.DragFormat) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            });
            area.AddHandler(DragDrop.DropEvent, (_, e) =>
            {
                if (DataContext is ShowViewModel { IsEffectsMode: true } vm && e.DataTransfer.TryGetValue(EffectLibraryViewModel.DragFormat) is { } effect) vm.Effects.DropEffect(effect);
                e.Handled = true;
            });
        }
    }

    /// <summary>The music panel opens: it shows the audio output the sound comes out of now. Not read before, so that
    /// showing the screen starts no audio.</summary>
    private void OnMusicOpened(object? sender, EventArgs e) => (DataContext as ShowViewModel)?.Music?.Calibration.RefreshDevice();

    /// <summary>A double-click on a clip group opens it, as on one of its copies in the lanes.</summary>
    private void OnGroupDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is ShowViewModel vm && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null) vm.Timeline.EditGroupCommand.Execute(null);
    }

    /// <summary>The transport's keys, before the focused control gets them. Never while a text box has the focus:
    /// there Space, the arrows and Esc belong to the typing; nor while a part is still switching its lights off. Esc clears the loop selection from anywhere in the
    /// view; the others act while the focus is in the lanes, the transport row or the timeline's bar. While clips are
    /// selected the arrows in the lanes move those, not the playhead; Delete removes them.</summary>
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ShowViewModel { IsSwitching: false } vm || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Visual focused || focused is TextBox or ComboBox { IsDropDownOpen: true }) return;
        bool shift = e.KeyModifiers == KeyModifiers.Shift;
        if (e.KeyModifiers != KeyModifiers.None && !shift) return;
        if (e.Key == Key.Escape)
        {
            if (shift || !vm.Timeline.HasLoopRange) return; // nothing to clear: Esc stays what it is elsewhere
            vm.Timeline.ClearLoopRangeCommand.Execute(null);
        }
        else
        {
            if (e.Key == Key.Delete && !shift && vm.IsTimelineMode && vm.Timeline.SelectedClip != null && (Within(Transport) || Within(LanesHost) || Within(TimelineBar)))
            {
                vm.Timeline.RemoveClipsCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (!Within(Transport) && !Within(LanesHost)) return;
            if (e.Key == Key.Space && focused is Button) return; // Space presses the button (or ticks the box) that has the focus
            int step = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0, tracks = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
            if (e.Key == Key.Space && !shift) vm.PlayPauseCommand.Execute(null);
            else if ((step != 0 || tracks != 0) && vm.IsTimelineMode && Within(LanesHost) && vm.Timeline.NudgeClips(step, shift, tracks)) { }
            else if (step == 0 || !vm.IsTimelineMode) return; // a scene has no playhead: the arrows move the focus as usual
            else if (shift) vm.Timeline.StepBeat(step);
            else vm.Timeline.StepFrame(step);
        }
        e.Handled = true;

        bool Within(Visual area) => focused == area || area.IsVisualAncestorOf(focused);
    }
}
