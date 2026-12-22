using System.Diagnostics;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Projections;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MapInformationTests
{
    [AvaloniaFact]
    public async Task CanopyInformationShowsMeasuredZeroAndHidesMissingValuesAfterPanning()
    {
        using Subject<MapViewportState> states = new();
        MapInformationPresenter information = new();
        using IDisposable binding = information.Bind(states, new Navigator(), null, new CanopyData());
        states.OnNext(State(10, 20, 8));
        await WaitAsync(() => information.Canopy?.Contains("75%", StringComparison.Ordinal) == true);
        Assert.Equal("Под кронами 75%", information.Canopy);
        states.OnNext(State(10, 21, 8));
        await WaitAsync(() => information.Canopy?.Contains("0%", StringComparison.Ordinal) == true);
        states.OnNext(State(10, 22, 8));
        Assert.Null(information.Canopy);
    }

    [Theory]
    [InlineData(TerrainKind.Field)]
    [InlineData(TerrainKind.River)]
    [InlineData(TerrainKind.Building)]
    [InlineData(TerrainKind.Lake)]
    [InlineData(TerrainKind.Clearing)]
    public async Task ForestReadingRequiresWoodlandAtCrosshair(TerrainKind coveringSurface)
    {
        NetTopologySuite.IO.WKTReader reader = new();
        MapFeature forest = new(1, TerrainKind.Forest, reader.Read(
            "POLYGON ((19 9, 22 9, 22 11, 19 11, 19 9), (20 9.5, 20 10.5, 20.2 10.5, 20.2 9.5, 20 9.5))").AsBinary(), "");
        MapFeature cover = new(2, coveringSurface,
            reader.Read("POLYGON ((19 9, 19.5 9, 19.5 11, 19 11, 19 9))").AsBinary(), "");
        CanopyData data = new([forest, cover]);
        Assert.Null(await ForestMapInspector.ReadAsync(data, new(10, 19.25), 1, default));
        Assert.Null(await ForestMapInspector.ReadAsync(data, new(10, 20.1), 1, default));
        Assert.Null(await ForestMapInspector.ReadAsync(data, new(10, 18.9), 1, default));
        Assert.Equal(75, (await ForestMapInspector.ReadAsync(data, new(10, 19.75), 1, default))?.CoverPercent);
    }

    private sealed class CanopyData(IReadOnlyList<MapFeature>? features = null) : IGeodataRepository
    {
        public DataPackageInfo Info { get; } = new("test", new(18, 8, 23, 12), "", false, "") { HasCanopySamples = true };

        public Task<CanopySample?> ReadCanopyAsync(GeoCoordinate coordinate, CancellationToken cancellationToken) =>
            Task.FromResult<CanopySample?>(coordinate.Longitude switch
            {
                < 20.5 => new(75),
                < 21.5 => new(0),
                _ => null
            });

        public Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MapFeature>>(features ?? [new(1, TerrainKind.Forest,
                new NetTopologySuite.IO.WKTReader().Read("POLYGON ((19 9, 23 9, 23 11, 19 11, 19 9))").AsBinary(), "")]);
    }

    [AvaloniaFact]
    public void CameraInformationUsesGroundDistanceAndActualNavigatorMaximum()
    {
        using Subject<MapViewportState> states = new();
        Navigator navigator = new()
        {
            OverrideResolutions = [64, 32, 16, 8, 4, 2, 1],
            OverrideZoomBounds = new(0.5, 64)
        };
        MapInformationPresenter information = new();
        using IDisposable binding = information.Bind(states, navigator, null);

        states.OnNext(State(60, 20, 8));
        Assert.Equal("60°00′00″N 20°00′00″E", information.Coordinates);
        Assert.Equal("≈ 1:15 118", information.Scale);
        Assert.Equal("3/7", information.Zoom);
        Assert.Equal("200 м", information.Distance);
        Assert.Equal(50, information.BarWidth, 6);

        states.OnNext(State(60, 20, 4) with { Rotation = 45 });
        Assert.Equal("≈ 1:7 559", information.Scale);
        Assert.Equal("4/7", information.Zoom);
        Assert.Equal("100 м", information.Distance);
        Assert.Equal(50, information.BarWidth, 6);

        states.OnNext(State(0, 20, 8));
        Assert.Equal("≈ 1:30 236", information.Scale);
        Assert.Equal("500 м", information.Distance);
        Assert.Equal(62.5, information.BarWidth, 6);
        states.OnNext(State(0, 20, 128));
        Assert.Equal("10 км", information.Distance);
        Assert.Equal(78.125, information.BarWidth, 6);
    }

    [AvaloniaFact]
    public void CoordinatesCarrySecondsAndShowSouthernAndWesternHemispheres()
    {
        using Subject<MapViewportState> states = new();
        MapInformationPresenter information = new();
        using IDisposable binding = information.Bind(states, new Navigator(), null);
        states.OnNext(State(-12.9999999, -45.9999999, 8));
        Assert.Equal("13°00′00″S 46°00′00″W", information.Coordinates);
        Assert.Equal("—/—", information.Zoom);
    }

    [AvaloniaFact]
    public async Task CenterElevationRejectsLateResultsAndStopsOnDeactivation()
    {
        using Subject<MapViewportState> states = new();
        ControlledElevation provider = new();
        MapInformationPresenter information = new();
        using IDisposable binding = information.Bind(states, new Navigator(), provider);
        states.OnNext(State(10, 20, 8));
        ElevationRequest first = await provider.NextAsync();
        Assert.InRange(first.Coordinate.Latitude, 9.99999, 10.00001);
        Assert.InRange(first.Coordinate.Longitude, 19.99999, 20.00001);

        states.OnNext(State(11, 21, 8));
        Assert.Equal("↑ —", information.Elevation);
        ElevationRequest second = await provider.NextAsync();
        Assert.True(first.Token.IsCancellationRequested);
        second.Result.SetResult([1234.4]);
        await WaitAsync(() => information.Elevation == "↑ 1234 м");
        Assert.Contains("synthetic DEM", information.ElevationDescription, StringComparison.Ordinal);
        first.Result.SetResult([999]);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("↑ 1234 м", information.Elevation);

        states.OnNext(State(12, 22, 8));
        ElevationRequest third = await provider.NextAsync();
        binding.Dispose();
        Assert.True(third.Token.IsCancellationRequested);
        third.Result.SetResult([888]);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("↑ —", information.Elevation);
    }

    [AvaloniaTheory]
    [InlineData("missing")]
    [InlineData("nonfinite")]
    [InlineData("error")]
    public async Task MissingOrUnreadableDemNeverInventsHeight(string mode)
    {
        using Subject<MapViewportState> states = new();
        ControlledElevation provider = new();
        MapInformationPresenter information = new();
        using IDisposable binding = information.Bind(states, new Navigator(), provider);
        states.OnNext(State(10, 20, 8));
        ElevationRequest request = await provider.NextAsync();
        if (mode == "error")
        {
            request.Result.SetException(new IOException("synthetic read failure"));
            await WaitAsync(() => information.ElevationDescription.Contains("Ошибка", StringComparison.Ordinal));
        }
        else
        {
            request.Result.SetResult([mode == "missing" ? null : double.NaN]);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal("↑ —", information.Elevation);
    }

    [AvaloniaTheory]
    [InlineData(320, 640)]
    [InlineData(412, 860)]
    [InlineData(800, 420)]
    [InlineData(1280, 850)]
    public void InformationAvoidsControlsAndPassesClicksToMap(int width, int height)
    {
        using MapViewModel viewModel = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData()), new MemorySettings(), new MemoryClipboard());
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds, new MemoryData())) { ViewModel = viewModel };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        MapOverlayControlsView overlay = view.FindControl<MapOverlayControlsView>("MapOverlay")!;
        overlay.FindControl<Button>("LocationButton")!.IsVisible = true;
        Border panel = overlay.FindControl<Border>("MapInformation")!;
        MapInformationPresenter information = Assert.IsType<MapInformationPresenter>(panel.DataContext);
        HeadlessTouch.Present();
        Assert.NotEqual("—", information.Coordinates);
        Point origin = panel.TranslatePoint(default, window)!.Value;
        Assert.InRange(origin.X, 0, width - panel.Bounds.Width);
        Assert.InRange(panel.Bounds.Bottom, 1, map.Bounds.Height);
        foreach (string name in new[] { "ZoomInButton", "ZoomOutButton", "NorthButton", "LocationButton" })
        {
            Button button = overlay.FindControl<Button>(name)!;
            if (!button.IsEffectivelyVisible)
            {
                continue;
            }
            Rect buttonBounds = new(button.TranslatePoint(default, window)!.Value, button.Bounds.Size);
            Assert.False(buttonBounds.Intersects(new Rect(origin, panel.Bounds.Size)));
        }

        double before = map.Map.Navigator.Viewport.Resolution;
        Button zoom = overlay.FindControl<Button>("ZoomInButton")!;
        Assert.Equal(width >= 760, zoom.IsEffectivelyVisible);
        if (width < 760)
        {
            using HeadlessTouch touch = new(window);
            touch.Pinch(map, 2);
        }
        else
        {
            Point zoomPoint = zoom.TranslatePoint(new Point(zoom.Bounds.Width / 2, zoom.Bounds.Height / 2), window)!.Value;
            Click(window, zoomPoint);
        }
        Assert.True(map.Map.Navigator.Viewport.Resolution < before);
        Assert.NotEqual("—/—", information.Zoom);
        // The passive information area must preserve point-adding and camera gestures underneath.
        Button search = overlay.FindControl<PlaceSearchView>("PlaceSearch")!.FindControl<Button>("OpenPlaceSearch")!;
        Avalonia.Controls.Primitives.ToggleButton mode = overlay.FindControl<Avalonia.Controls.Primitives.ToggleButton>("AddPointMode")!;
        Assert.Equal(search.Bounds.Height, mode.Bounds.Height);
        Assert.Equal(search.TranslatePoint(default, window)!.Value.X, mode.TranslatePoint(default, window)!.Value.X);
        if (OperatingSystem.IsWindows())
        {
            double searchTop = search.TranslatePoint(default, overlay)!.Value.Y;
            double modeTop = mode.TranslatePoint(default, overlay)!.Value.Y;
            Assert.InRange(searchTop, 0, 16);
            Assert.InRange(modeTop - (searchTop + search.Bounds.Height), 0, 12);
        }

        Point modePoint = mode.TranslatePoint(new Point(mode.Bounds.Width / 2, mode.Bounds.Height / 2), window)!.Value;
        Point mapPoint = panel.TranslatePoint(new Point(panel.Bounds.Width / 2, panel.Bounds.Height / 2), window)!.Value;
        Click(window, modePoint);
        Assert.False(viewModel.AddMode);
        Click(window, mapPoint);
        Assert.Empty(viewModel.Points);
        Click(window, modePoint);
        Assert.True(viewModel.AddMode);
        Click(window, mapPoint);
        Assert.Single(viewModel.Points);
        window.Close();
    }

    private static void Click(Window window, Point point)
    {
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static MapViewportState State(double latitude, double longitude, double resolution)
    {
        (double x, double y) = SphericalMercator.FromLonLat(longitude, latitude);
        return new(x, y, resolution, 0);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(condition());
    }

    private sealed class ControlledElevation : IElevationProvider
    {
        private readonly System.Threading.Channels.Channel<ElevationRequest> _requests =
            System.Threading.Channels.Channel.CreateUnbounded<ElevationRequest>();

        public ElevationSource Source { get; } = new("synthetic DEM", "test", "synthetic datum", 30,
            "synthetic test fixture", new Uri("https://example.com/license"));

        public Task<IReadOnlyList<double?>> ReadAsync(IReadOnlyList<GeoCoordinate> points, CancellationToken cancellationToken)
        {
            ElevationRequest request = new(Assert.Single(points), new(), cancellationToken);
            Assert.True(_requests.Writer.TryWrite(request));
            return request.Result.Task;
        }

        public async Task<ElevationRequest> NextAsync()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            return await _requests.Reader.ReadAsync(timeout.Token);
        }
    }

    private sealed record ElevationRequest(GeoCoordinate Coordinate,
        TaskCompletionSource<IReadOnlyList<double?>> Result, CancellationToken Token);
}
