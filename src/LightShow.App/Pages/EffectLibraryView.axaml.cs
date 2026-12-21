using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LightShow.App.Pages;

/// <summary>Shows an <see cref="EffectLibraryViewModel"/>. A double click activates an entry; with
/// <see cref="AllowDrag"/> an entry can be dragged out (onto the timeline lanes).</summary>
public partial class EffectLibraryView : UserControl
{
    public static readonly StyledProperty<bool> AllowDragProperty = AvaloniaProperty.Register<EffectLibraryView, bool>(nameof(AllowDrag));

    private PointerPressedEventArgs? _press; // a press on an entry that may become a drag
    private EffectLibraryItem? _pressed;
    private Point _at;

    public EffectLibraryView()
    {
        InitializeComponent();
        // The list itself handles presses (it selects), so these listen to handled ones too.
        List.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        List.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        List.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        // While the list has the focus a clicked entry plays on the lights; the view model ends that when the focus leaves.
        List.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsKeyboardFocusWithinProperty && DataContext is EffectLibraryViewModel vm) vm.HasFocus = List.IsKeyboardFocusWithin;
        };
        List.DoubleTapped += (_, e) =>
        {
            if (ItemAt(e.Source) is { } item) (DataContext as EffectLibraryViewModel)?.Activate(item);
        };
    }

    public bool AllowDrag { get => GetValue(AllowDragProperty); set => SetValue(AllowDragProperty, value); }

    private static EffectLibraryItem? ItemAt(object? source) => (source as StyledElement)?.DataContext as EffectLibraryItem;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is EffectLibraryViewModel vm) vm.HasFocus = false; // the screen was left
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && ItemAt(e.Source) is { } clicked && DataContext is EffectLibraryViewModel vm)
        {
            // On the way down the press has not moved the focus here yet; on the way up it has, or it never will.
            if (e.Route == RoutingStrategies.Tunnel)
            {
                vm.HasFocus = true;
                vm.Click(clicked);
            }
            else vm.HasFocus = List.IsKeyboardFocusWithin;
        }
        _pressed = AllowDrag && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? ItemAt(e.Source) : null;
        (_press, _at) = (_pressed == null ? null : e, e.GetPosition(this));
    }

    private async void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { } press || _pressed is not { } item) return;
        var moved = e.GetPosition(this) - _at;
        if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6) return; // still a click
        _press = null;
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(EffectLibraryViewModel.DragFormat, item.Info));
        try { await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Copy); }
        catch (Exception) { /* no drag and drop on this platform: the entry can still be added with the button */ }
    }
}
