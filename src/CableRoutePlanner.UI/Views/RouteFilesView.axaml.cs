using Avalonia.ReactiveUI;
using CableRoutePlanner.ViewModels;

namespace CableRoutePlanner.UI.Views;

public partial class RouteFilesView : ReactiveUserControl<RouteFilesViewModel>
{
    public RouteFilesView() => InitializeComponent();
}
