using Avalonia;
using Avalonia.Controls;

namespace LightShow.App.Pages;

public partial class ScanView : UserControl
{
    public ScanView() => InitializeComponent();

    /// <summary>What the button that ends a capture says. "Stop" where the view sits in the wizard, which has a
    /// Cancel of its own.</summary>
    public static readonly StyledProperty<string> CancelTextProperty = AvaloniaProperty.Register<ScanView, string>(nameof(CancelText), "Cancel");
    public string CancelText { get => GetValue(CancelTextProperty); set => SetValue(CancelTextProperty, value); }
}
