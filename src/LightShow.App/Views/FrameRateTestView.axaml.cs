using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace LightShow.App.Views;

/// <summary>The frame-rate test of one device (its data context is a <see cref="ViewModels.FrameRateTestViewModel"/>).</summary>
public partial class FrameRateTestView : UserControl
{
    /// <summary>What "Close (lights off)" runs: the screen that shows the test stops it and takes it away.</summary>
    public static readonly StyledProperty<ICommand?> CloseCommandProperty =
        AvaloniaProperty.Register<FrameRateTestView, ICommand?>(nameof(CloseCommand));

    public FrameRateTestView() => InitializeComponent();

    public ICommand? CloseCommand
    {
        get => GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }
}
