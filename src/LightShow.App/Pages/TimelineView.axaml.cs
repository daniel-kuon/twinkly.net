using Avalonia.Controls;
using Avalonia.Input;

namespace LightShow.App.Pages;

public partial class TimelineView : UserControl
{
    public TimelineView() => InitializeComponent();

    /// <summary>Esc clears the loop selection, unless a text box has the focus: there Esc belongs to the typing.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None || DataContext is not TimelineViewModel vm) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
        vm.ClearLoopRangeCommand.Execute(null);
        e.Handled = true;
    }
}
