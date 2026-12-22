using Avalonia.Controls;
using Avalonia.Input;

namespace LightShow.App.Pages;

public partial class ParamEditorView : UserControl
{
    public ParamEditorView() => InitializeComponent();

    /// <summary>Up and Down in a key's number box stay in the box: the list of keys would pick the next key with them.</summary>
    private void OnKeyRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox && e.Key is Key.Up or Key.Down) e.Handled = true;
    }
}
