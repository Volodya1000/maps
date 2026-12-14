using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.ReactiveUI;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.Behaviors;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.ViewModels;
using ReactiveUI;

namespace CableRoutePlanner.UI.Views;

public partial class MapView : ReactiveUserControl<MapViewModel>
{
    private readonly BottomSheetController _sheet = new();
    private readonly Func<Mapsui.UI.Avalonia.MapControl, GeoBounds, IMapAdapter> _adapterFactory;
    private readonly IElevationProvider? _elevations;
    private readonly IGeodataRepository? _geodata;
    private readonly SettingsViewModel? _settings;
    private readonly MapInformationPresenter _information = new();

    public MapView(Func<Mapsui.UI.Avalonia.MapControl, GeoBounds, IMapAdapter> adapterFactory, IElevationProvider? elevations = null, IGeodataRepository? geodata = null, SettingsViewModel? settings = null)
    {
        _adapterFactory = adapterFactory;
        _elevations = elevations;
        _geodata = geodata;
        _settings = settings;
        InitializeComponent();
        MapOverlay.SetInformation(_information);
        this.WhenActivated(Activate);
        SizeChanged += OnSizeChanged;
    }

    private void Activate(CompositeDisposable lifetime)
    {
        MapViewModel viewModel = ViewModel!;
        // Detach subscriptions and cancel their tasks before disposing the adapter.
        CompositeDisposable bindings = new CompositeDisposable().DisposeWith(lifetime);
        IMapAdapter adapter = _adapterFactory(MapControl, viewModel.DataInfo.Bounds).DisposeWith(lifetime);
        bool inspectForest = _settings?.ShowForestInformation ?? true;
        CanopyCrosshair.IsVisible = inspectForest && _geodata?.Info.HasCanopySamples == true;
        _information.Bind(adapter.ViewportStateChangedStream, MapControl.Map.Navigator, _elevations, inspectForest ? _geodata : null).DisposeWith(bindings);
        adapter.ViewportStateChangedStream
            .Subscribe(state => viewModel.UpdateViewportState(state))
            .DisposeWith(bindings);
        Disposable.Create(() => viewModel.UpdateViewportState(adapter.CurrentViewportState))
            .DisposeWith(lifetime);
        MapGestureBindings.Bind(viewModel, adapter, bindings);
        MapLayerBindings.Bind(viewModel, adapter, bindings);
        _sheet.Bind(SheetHandleButton, this, AdaptLayout).DisposeWith(bindings);
        bool active = true;
        Disposable.Create(() => active = false).DisposeWith(bindings);
        void FitPhoneCrossings()
        {
            if (active && SheetHandleButton.IsVisible && viewModel.SelectedRoute is { IsConceptual: true } route)
            {
                adapter.FitCrossingRoute(route, MapOverlay.ToolbarBottom);
            }
        }
        viewModel.BuildRoutes.ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (viewModel.HasRoute)
                {
                    ToolTabs.SelectedIndex = 1;
                    if (viewModel.SelectedRoute?.ConceptualCrossings is { Count: > 1 })
                    {
                        _sheet.SetExpanded(false);
                    }
                }
                AdaptLayout();
                Avalonia.Threading.Dispatcher.UIThread.Post(FitPhoneCrossings, Avalonia.Threading.DispatcherPriority.Loaded);
            }).DisposeWith(bindings);
        viewModel.WhenAnyValue(vm => vm.HasRoute).Skip(1)
            .Subscribe(hasRoute =>
            {
                if (!hasRoute)
                {
                    ToolTabs.SelectedIndex = 0;
                }
                AdaptLayout();
            }).DisposeWith(bindings);
        viewModel.WhenAnyValue(vm => vm.PointCount)
            .Subscribe(_ => AdaptLayout()).DisposeWith(bindings);
        viewModel.Tracking?.WhenAnyValue(vm => vm.CompactProgressText)
            .Subscribe(_ => AdaptLayout()).DisposeWith(bindings);
        MapOverlay.ZoomInRequested += adapter.ZoomIn;
        MapOverlay.ZoomOutRequested += adapter.ZoomOut;
        MapOverlay.ResetNorthRequested += adapter.ResetNorth;
        MapOverlay.CenterLocationRequested += adapter.CenterOnLocation;
        Disposable.Create(() =>
        {
            MapOverlay.ZoomInRequested -= adapter.ZoomIn;
            MapOverlay.ZoomOutRequested -= adapter.ZoomOut;
            MapOverlay.ResetNorthRequested -= adapter.ResetNorth;
            MapOverlay.CenterLocationRequested -= adapter.CenterOnLocation;
        }).DisposeWith(bindings);
        adapter.NorthIndicatorRotationChangedStream
            .Subscribe(MapOverlay.SetNorthIndicatorRotation).DisposeWith(bindings);
        adapter.InitializeViewport(viewModel.ViewportState);
        adapter.SetPoints(viewModel.Points.ToArray());
        adapter.SetRoutes(viewModel.Alternatives.ToArray(), viewModel.SelectedRoute?.Id);
        adapter.SetRouteVertices(viewModel.RouteVertices.ToArray(), viewModel.ShowAllRouteVertices);
        viewModel.WhenAnyValue(vm => vm.OpenedRouteVersion).Subscribe(_ =>
        {
            if (!viewModel.ConsumeRouteOpen())
            {
                return;
            }
            _sheet.SetExpanded(viewModel.SelectedRoute?.ConceptualCrossings is not { Count: > 1 });
            ToolTabs.SelectedIndex = 1;
            AdaptLayout();
            // The mobile sheet changes the usable map size. Fit after layout and
            // after queued viewport restoration, so an old camera cannot win.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (active)
                {
                    adapter.SetRoutes([], null);
                    adapter.SetRoutes(viewModel.Alternatives.ToArray(), viewModel.SelectedRoute?.Id);
                    FitPhoneCrossings();
                }
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }).DisposeWith(bindings);
        AdaptLayout();

    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs args) => AdaptLayout();

    private void ShowTraversal(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        ToolTabs.SelectedIndex = 2;

    private void AdaptLayout()
    {
        MapViewModel? viewModel = ViewModel;
        BottomSheetLayout layout = BottomSheetLayout.Create(Bounds.Width, Bounds.Height, _sheet.IsExpanded,
            viewModel?.SelectedRoute?.IsConceptual == true);
        bool narrow = layout.IsNarrow;
        if (narrow && layout.Height is { } sheetHeight)
        {
            layout = layout with { Height = Math.Min(sheetHeight, Math.Max(BottomSheetLayout.CollapsedHeight, Bounds.Height - MapOverlay.MinimumMapHeight)) };
        }
        MapOverlay.SetZoomButtonsVisible(!narrow && !OperatingSystem.IsAndroid());
        PointEditorScroll.VerticalScrollBarVisibility = narrow
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        PointEditorLayout.RowDefinitions = new(narrow ? "Auto,Auto" : "Auto,*");
        WaypointListScroll.VerticalScrollBarVisibility = narrow
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        PointEditingHint.Text = narrow
            ? "Добавьте точки на карте или введите координаты. Маркеры можно перетаскивать."
            : "Нажмите на карту, чтобы добавить точки. Маркеры можно перетаскивать; вращайте карту правой кнопкой мыши.";
        // Keep camera fitting and overlay controls in the visible map rectangle,
        // above the phone sheet rather than behind it.
        MapArea.Margin = narrow ? new Thickness(0, 0, 0, layout.Height!.Value) : default;
        Layout.ColumnDefinitions = new(narrow ? "*" : "*,350");
        Layout.RowDefinitions = new("*");
        Grid.SetColumn(MapArea, 0);
        Grid.SetColumnSpan(MapArea, narrow ? 2 : 1);
        Grid.SetRow(SidePanel, 0);
        Grid.SetColumn(SidePanel, narrow ? 0 : 1);
        Grid.SetColumnSpan(SidePanel, narrow ? 2 : 1);
        SidePanel.VerticalAlignment = narrow
            ? Avalonia.Layout.VerticalAlignment.Bottom
            : Avalonia.Layout.VerticalAlignment.Stretch;
        SheetHandleButton.IsVisible = narrow;
        ToolTabs.IsVisible = !narrow || _sheet.IsExpanded;
        SheetHandleText.Text = narrow && !_sheet.IsExpanded
            ? viewModel?.Tracking is { HasRoute: true } tracking
                ? "↑ " + tracking.CompactProgressText
                : viewModel?.SelectedRoute is { } route
                    ? $"↑ Маршрут · {route.Metrics.LengthMetres:N0} м"
                    : $"↑ Точки: {viewModel?.PointCount ?? 0} · открыть панель"
            : layout.HandleText;

        if (narrow)
        {
            SidePanel.Height = layout.Height!.Value;
            SidePanel.BorderThickness = new(1, 1, 1, 0);
            SidePanel.Padding = new(layout.Padding);
        }
        else
        {
            SidePanel.ClearValue(HeightProperty);
            SidePanel.BorderThickness = new(1, 0, 0, 0);
            SidePanel.Padding = new(18);
        }
    }
}
