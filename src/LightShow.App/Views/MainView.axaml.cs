using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using LightShow.App.ViewModels;

namespace LightShow.App.Views;

public partial class MainView : UserControl
{
    public MainView() => InitializeComponent();

    /// <summary>The navigation must always have a selection, but only once the shell is in: a list that must have one
    /// picks its first entry the moment it gets its entries and writes that to the shell, before the shell's own page
    /// reaches it. The first screen (the wizard, which searches the network when entered) would be entered and left
    /// on every start that opens on another one.</summary>
    protected override void OnDataContextEndUpdate()
    {
        base.OnDataContextEndUpdate();
        if (DataContext is ShellViewModel && Nav is { } nav) nav.SelectionMode = SelectionMode.AlwaysSelected;
    }

    // On the window (the single view's root on a phone), not on this view: a key pressed with the focus nowhere,
    // e.g. after the Undo button that had it went grey, does not pass through here.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        TopLevel.GetTopLevel(this)?.AddHandler(KeyDownEvent, OnShellKey);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        TopLevel.GetTopLevel(this)?.RemoveHandler(KeyDownEvent, OnShellKey);
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Ctrl+Z and Ctrl+Y on the Show screen also with the focus outside it, e.g. on the top bar's Undo
    /// button after a click there. The Show screen's own key bindings and a text box (its own undo) come first.</summary>
    private void OnShellKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.Control || e.Source is TextBox
            || DataContext is not ShellViewModel { IsShowPage: true, CanInteract: true, ShowPage: { } show }) return;
        var command = e.Key == Key.Z ? show.UndoCommand : e.Key == Key.Y ? show.RedoCommand : null;
        if (command == null) return;
        command.Execute(null);
        e.Handled = true;
    }
}
