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
        SizeChanged += (_, _) => AdaptLayout();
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

    private void AdaptLayout()
    {
        bool compact = Bounds.Width < 600;
        Classes.Set("compact", compact);
        PlaceSearch.SetCompact(compact);
        PlaceSearch.MaxHeight = Bounds.Height * 0.4;
        Grid.SetRow(SearchSlot, compact ? 0 : 1);
        Grid.SetRow(PointToolbar, compact ? 1 : 2);
        SearchSlot.Margin = compact ? new Thickness(8, 8, 6, 0) : new Thickness(14, 8, 14, 0);
        InformationSlot.Margin = compact ? new Thickness(60, 0, 60, 0) : default;
        PointToolbar.Margin = compact ? new Thickness(8, 6, 0, 0) : new Thickness(14, 6, 0, 0);
        NorthButton.Margin = compact ? new Thickness(6, 8, 8, 0) : new Thickness(14);
        LocationButton.Margin = compact ? new Thickness(6, 6, 8, 0) : new Thickness(14, 8, 14, 0);
        AddModeLabel.Text = compact ? "Точки\nкасанием" : "Точки касанием";
        BrowseModeLabel.Text = compact ? "Обзор\nкарты" : "Обзор карты";
    }

    private void ZoomInClicked(object? sender, RoutedEventArgs e) => ZoomInRequested?.Invoke();

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomOutRequested?.Invoke();

    private void ResetNorthClicked(object? sender, RoutedEventArgs e) => ResetNorthRequested?.Invoke();

    private void CenterLocationClicked(object? sender, RoutedEventArgs e) => CenterLocationRequested?.Invoke();
}
