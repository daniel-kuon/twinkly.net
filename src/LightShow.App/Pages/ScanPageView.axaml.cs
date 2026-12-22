using Avalonia.Controls;

namespace LightShow.App.Pages;

public partial class ScanPageView : UserControl
{
    public ScanPageView() => InitializeComponent();

    /// <summary>A step must always be selected, but only once the view model is in (as the navigation in
    /// <c>MainView</c>): a list that must have a selection picks its first entry the moment it gets its entries and
    /// writes that to the view model. A view built while a later step shows would go to step 1 and back.</summary>
    protected override void OnDataContextEndUpdate()
    {
        base.OnDataContextEndUpdate();
        if (DataContext is ScanPageViewModel && Steps is { } steps) steps.SelectionMode = SelectionMode.AlwaysSelected;
    }
}
