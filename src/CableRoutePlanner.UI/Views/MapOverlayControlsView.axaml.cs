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
    private bool _isAndroid = OperatingSystem.IsAndroid();

    // Three 48 dp actions, two 8 dp gaps, and 8 dp at the top and bottom.
    internal double MinimumMapHeight => _isAndroid ? 176 : 0;

    internal double ToolbarBottom => (_isAndroid ? RightControls : PointToolbar)
        .TranslatePoint(new Avalonia.Point(0, (_isAndroid ? RightControls : PointToolbar).Bounds.Height), this)?.Y ?? 0;

    public MapOverlayControlsView()
    {
        InitializeComponent();
        NorthArrow.RenderTransform = _northArrowRotation;
        SizeChanged += (_, _) => AdaptLayout();
        SetAndroidLayout(_isAndroid);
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

    internal void SetAndroidLayout(bool isAndroid)
    {
        _isAndroid = isAndroid;
        Classes.Set("android", isAndroid);
        PointToolbar.IsVisible = !isAndroid;
        AndroidPointSlot.IsVisible = isAndroid;
        Grid.SetRowSpan(RightControls, isAndroid ? 4 : 3);
        MapNotices.Margin = isAndroid ? new Thickness(0, 0, 64, 0) : default;
        ForestInformation.Margin = isAndroid ? new Thickness(8, 0, 64, 12) : new Thickness(14, 0, 14, 12);
        AdaptLayout();
    }

    private void AdaptLayout()
    {
        bool compact = _isAndroid || Bounds.Width < 600;
        bool windows = !_isAndroid && OperatingSystem.IsWindows();
        bool toolbarAtTop = compact || windows;
        Classes.Set("compact", compact);
        Classes.Set("windows", windows);
        PlaceSearch.SetCompact(compact);
        PlaceSearch.MaxHeight = Bounds.Height * 0.4;
        Grid.SetRow(SearchSlot, toolbarAtTop ? 0 : 1);
        Grid.SetRow(PointToolbar, toolbarAtTop ? 1 : 2);
        SearchSlot.Margin = compact ? new Thickness(8, 8, 6, 0) : new Thickness(14, 8, 14, 0);
        InformationSlot.Margin = compact ? new Thickness(64, 0, 64, 0) : default;
        PointToolbar.Margin = compact ? new Thickness(8, 6, 0, 0) : new Thickness(14, 6, 0, 0);
        RightControls.Margin = compact ? new Thickness(8, 8, 8, 0) : new Thickness(14, 14, 14, 0);
        NorthButton.Margin = default;
        LocationButton.Margin = default;
    }

    private void ZoomInClicked(object? sender, RoutedEventArgs e) => ZoomInRequested?.Invoke();

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => ZoomOutRequested?.Invoke();

    private void ResetNorthClicked(object? sender, RoutedEventArgs e) => ResetNorthRequested?.Invoke();

    private void CenterLocationClicked(object? sender, RoutedEventArgs e) => CenterLocationRequested?.Invoke();
}
