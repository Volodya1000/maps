using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.ReactiveUI;
using CableRoutePlanner.ViewModels;
using CableRoutePlanner.UI.MapAdapters;

namespace CableRoutePlanner.UI.Views;

public partial class MapOverlayControlsView : ReactiveUserControl<MapViewModel>
{
    private readonly RotateTransform _northArrowRotation = new();

    internal double ToolbarBottom => PointToolbar.TranslatePoint(new Avalonia.Point(0, PointToolbar.Bounds.Height), this)?.Y ?? 0;

    public MapOverlayControlsView()
    {
        InitializeComponent();
        NorthArrow.RenderTransform = _northArrowRotation;
        SizeChanged += (_, _) => PlaceSearch.MaxHeight = Bounds.Height * 0.4;
    }

    public event Action? ZoomInRequested;

    public event Action? ZoomOutRequested;

    public event Action? ResetNorthRequested;

    public event Action? CenterLocationRequested;

    public void SetNorthIndicatorRotation(double angle) => _northArrowRotation.Angle = angle;

    public void SetInformation(MapInformationPresenter information)
    {
        MapInformation.DataContext = information;
        ForestInformation.DataContext = information;
    }

    public void SetZoomButtonsVisible(bool visible)
    {
        ZoomInButton.IsVisible = visible;
        ZoomOutButton.IsVisible = visible;
    }

    private void ZoomInClicked(object? sender, RoutedEventArgs e) => ZoomInRequested?.Invoke();

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomOutRequested?.Invoke();

    private void ResetNorthClicked(object? sender, RoutedEventArgs e) => ResetNorthRequested?.Invoke();

    private void CenterLocationClicked(object? sender, RoutedEventArgs e) => CenterLocationRequested?.Invoke();
}
