using Avalonia;
using System.Reactive.Subjects;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input.Raw;
using Avalonia.Headless.XUnit;
using Avalonia.Headless;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class LocationUiTests
{
    [AvaloniaFact]
    public void DesktopSettingsUseGenericTitleAndHideLocationSection()
    {
        using SettingsViewModel viewModel = new(new NavigationHost(), new MemorySettings());
        var view = new SettingsView { ViewModel = viewModel };
        var window = new Window { Content = view, Width = 600, Height = 800 };
        window.Show();

        TextBlock title = view.FindControl<TextBlock>("SettingsTitle")!;
        Control locationSection = view.FindControl<Control>("LocationSection")!;

        Assert.Equal("Настройки", title.Text);
        Assert.False(locationSection.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AndroidSettingsShowLocationSectionAndImmediateToggle()
    {
        using LocationController controller = CreateController();
        using SettingsViewModel viewModel = new(new NavigationHost(), new MemorySettings(), controller);
        var view = new SettingsView { ViewModel = viewModel };
        var window = new Window { Content = view, Width = 600, Height = 800 };
        window.Show();

        ToggleSwitch toggle = view.FindControl<ToggleSwitch>("LocationToggle")!;
        Control locationSection = view.FindControl<Control>("LocationSection")!;

        Assert.True(locationSection.IsEffectivelyVisible);
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.Equal("Показывать моё местоположение", toggle.Content);

        using HeadlessTouch touch = new(window);
        await Task.Yield();
        HeadlessTouch.Present();
        // Fluent places the actual switch track below the content header.
        Point target = toggle.TranslatePoint(new Point(20, toggle.Bounds.Height - 16), window)!.Value;
        touch.Send(RawPointerEventType.TouchBegin, target);
        touch.Send(RawPointerEventType.TouchEnd, target);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(viewModel.ShowLocation);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AndroidMapShowsOnlyValidTraversalActionsAndCompactCollapsedProgress()
    {
        UiLocationService location = new();
        using LocationController controller = new(location, new UiHeadingService(), new UiLocationPreferences());
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = TestData.CreateMapViewModel(
            new NavigationHost(),
            new Application.PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData()),
            new MemorySettings(),
            new MemoryClipboard(),
            tracking);
        var view = new MapView((control, bounds) => new CableRoutePlanner.UI.MapAdapters.MapsuiMapAdapter(control, bounds))
        {
            ViewModel = viewModel
        };
        using Mapsui.UI.Avalonia.MapControl mapControlLifetime = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        var window = new Window { Content = view, Width = 600, Height = 800 };
        window.Show();
        viewModel.SelectedRoute = new RouteAlternative(
            Guid.NewGuid(),
            "Маршрут",
            [TestData.P(0, 0), TestData.P(45, 0)],
            new RouteMetrics(45, 45, 0, 0, 0, 0, 45, null));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        view.FindControl<TabControl>("ToolTabs")!.SelectedIndex = 2;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Border handle = view.FindControl<Border>("SheetHandleButton")!;
        using HeadlessTouch touch = new(window);
        Point handlePoint = await touch.TargetAsync(handle);
        Point expandedPoint = handlePoint + new Point(0, -80);
        touch.Send(RawPointerEventType.TouchBegin, handlePoint);
        touch.Send(RawPointerEventType.TouchUpdate, expandedPoint);
        touch.Send(RawPointerEventType.TouchEnd, expandedPoint);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Button locationButton = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "LocationButton");
        Assert.False(locationButton.IsEffectivelyVisible);
        Assert.True(view.FindControl<TabItem>("TraversalTab")!.IsVisible);
        Assert.True(view.FindControl<Control>("TrackingPanel")!.IsEffectivelyVisible);
        Button start = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "StartTraversalButton");
        Button pause = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PauseTraversalButton");
        Button resume = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ResumeTraversalButton");
        Button finish = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "FinishTraversalButton");
        Assert.True(start.IsEffectivelyVisible);
        Assert.False(pause.IsEffectivelyVisible);
        Assert.False(resume.IsEffectivelyVisible);
        Assert.False(finish.IsEffectivelyVisible);

        Assert.Equal("Начать прокладку кабеля", start.Content);
        Point disabledButtonPoint = await touch.TargetAsync(start);
        touch.Send(RawPointerEventType.TouchBegin, disabledButtonPoint);
        touch.Send(RawPointerEventType.TouchEnd, disabledButtonPoint);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        TextBlock locationRequirement = view.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => text.Name == "LocationStartRequirement");
        Button openSettings = view.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "OpenLocationSettingsButton");
        Assert.True(locationRequirement.IsEffectivelyVisible);
        Assert.Equal("Для отслеживания прокладки кабеля необходимо включить геолокацию", locationRequirement.Text);
        Assert.True(openSettings.IsEffectivelyVisible);
        Assert.False(start.IsEffectivelyVisible);
        Button cancel = view.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "CancelLocationStartButton");
        Point cancelPoint = await touch.TargetAsync(cancel);
        touch.Send(RawPointerEventType.TouchBegin, cancelPoint);
        touch.Send(RawPointerEventType.TouchEnd, cancelPoint);
        Assert.True(start.IsEffectivelyVisible);
        Assert.False(openSettings.IsEffectivelyVisible);
        disabledButtonPoint = await touch.TargetAsync(start);
        touch.Send(RawPointerEventType.TouchBegin, disabledButtonPoint);
        touch.Send(RawPointerEventType.TouchEnd, disabledButtonPoint);
        Assert.False(start.IsEffectivelyVisible);

        await tracking.SetLocationEnabledAsync(true);
        Point buttonPoint = await touch.TargetAsync(start);
        touch.Send(RawPointerEventType.TouchBegin, buttonPoint);
        touch.Send(RawPointerEventType.TouchEnd, buttonPoint);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(tracking.IsTraversalActive);
        Assert.False(start.IsEffectivelyVisible);
        Assert.True(pause.IsEffectivelyVisible);
        Assert.False(resume.IsEffectivelyVisible);
        Assert.True(finish.IsEffectivelyVisible);

        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-1);
        for (int metre = 0; metre <= 45; metre++)
        {
            location.Emit(new LocationMeasurement(TestData.P(metre, 0), 1, started.AddSeconds(metre)));
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal(100, tracking.Progress!.CoveragePercent, 2);
        Mapsui.UI.Avalonia.MapControl map = view.GetVisualDescendants().OfType<Mapsui.UI.Avalonia.MapControl>().Single();
        Assert.NotEmpty(map.Map.Layers.OfType<Mapsui.Layers.MemoryLayer>()
            .Single(layer => layer.Name == "Пройденный маршрут").Features);

        Point startPoint = await touch.TargetAsync(handle);
        Point endPoint = startPoint + new Point(0, 80);
        touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchBegin, startPoint);
        touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchUpdate, endPoint);
        touch.Send(Avalonia.Input.Raw.RawPointerEventType.TouchEnd, endPoint);
        Assert.Contains("Прокладка:", view.FindControl<TextBlock>("SheetHandleText")!.Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task GpsRequirementReplacesResumeUntilCancelledOrLocationEnabled()
    {
        using LocationController controller = CreateController();
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        tracking.SetRoute(new(Guid.NewGuid(), "Маршрут", [TestData.P(0, 0), TestData.P(100, 0)],
            new(100, 0, 100, 0, 0, 0, 100, null)));
        await tracking.SetLocationEnabledAsync(true);
        await tracking.Start.Execute().ToTask();
        await tracking.Pause.Execute().ToTask();
        await tracking.SetLocationEnabledAsync(false);
        TrackingPanelView view = new() { ViewModel = tracking };
        Window window = new() { Content = view, Width = 360, Height = 640 };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Button resume = view.FindControl<Button>("ResumeTraversalButton")!;
        Assert.True(resume.IsEffectivelyVisible);
        await tracking.Resume.Execute().ToTask();
        Assert.True(view.FindControl<TextBlock>("LocationStartRequirement")!.IsEffectivelyVisible);
        Assert.False(resume.IsEffectivelyVisible);
        await tracking.DismissLocationRequirementCommand.Execute().ToTask();
        Assert.True(resume.IsEffectivelyVisible);
        await tracking.Resume.Execute().ToTask();
        Assert.False(resume.IsEffectivelyVisible);
        await tracking.SetLocationEnabledAsync(true);
        Assert.False(view.FindControl<TextBlock>("LocationStartRequirement")!.IsEffectivelyVisible);
        Assert.True(resume.IsEffectivelyVisible);
        Assert.Equal(ProgressTrackingStatus.Paused, tracking.Progress!.Status);
        await tracking.Resume.Execute().ToTask();
        Assert.Equal(ProgressTrackingStatus.Active, tracking.Progress.Status);
        window.Close();
    }

    [AvaloniaFact]
    public void DesktopMapHidesTraversalPanelEvenWhenRouteIsSelected()
    {
        using MapViewModel viewModel = TestData.CreateMapViewModel(
            new NavigationHost(),
            new Application.PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData()),
            new MemorySettings(),
            new MemoryClipboard());
        var view = new MapView((control, bounds) => new CableRoutePlanner.UI.MapAdapters.MapsuiMapAdapter(control, bounds))
        {
            ViewModel = viewModel
        };
        using Mapsui.UI.Avalonia.MapControl mapControlLifetime = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        var window = new Window { Content = view, Width = 600, Height = 800 };
        window.Show();
        viewModel.SelectedRoute = new RouteAlternative(
            Guid.NewGuid(),
            "Маршрут",
            [TestData.P(0, 0), TestData.P(100, 0)],
            new RouteMetrics(100, 100, 0, 0, 0, 0, 100, null));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.DoesNotContain(view.GetVisualDescendants().OfType<TabItem>(),
            tab => Equals(tab.Header, "Прокладка") && tab.IsVisible);
        Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, "К прокладке →") && button.IsEffectivelyVisible);
        Assert.False(view.FindControl<Control>("TrackingPanel")!.IsEffectivelyVisible);
        Assert.False(view.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Name == "LocationButton").IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AndroidGpsCenterRequiresFreshFixAndHidesImmediatelyWhenDisabled()
    {
        UiLocationService location = new();
        using LocationController controller = new(location, new UiHeadingService(), new UiLocationPreferences());
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = CreateMap(tracking);
        MapOverlayControlsView overlay = new() { ViewModel = viewModel };
        Window window = new() { Content = overlay, Width = 360, Height = 640 };
        window.Show();
        Button button = overlay.FindControl<Button>("LocationButton")!;
        Assert.False(button.IsEffectivelyVisible);

        await tracking.SetLocationEnabledAsync(true);
        Assert.False(button.IsEffectivelyVisible);
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Fresh });
        Assert.False(button.IsEffectivelyVisible);
        location.EmitState(LocationServiceState.Enabled);
        location.Emit(new LocationMeasurement(TestData.P(0, 0), 5, DateTimeOffset.UtcNow));
        Assert.False(button.IsEffectivelyVisible);
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Fresh });
        Assert.True(button.IsEffectivelyVisible);

        int centerRequests = 0;
        overlay.CenterLocationRequested += () => centerRequests++;
        using HeadlessTouch touch = new(window);
        Point point = await touch.TargetAsync(button);
        touch.Send(RawPointerEventType.TouchBegin, point);
        touch.Send(RawPointerEventType.TouchEnd, point);
        Assert.Equal(1, centerRequests);

        await tracking.SetLocationEnabledAsync(false);
        Assert.False(button.IsEffectivelyVisible);
        await tracking.SetLocationEnabledAsync(true);
        Assert.False(button.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(LocationFixState.Stale, SystemLocationState.Enabled, LocationPermissionState.Fine, true)]
    [InlineData(LocationFixState.Searching, SystemLocationState.Enabled, LocationPermissionState.Fine, true)]
    [InlineData(LocationFixState.None, SystemLocationState.Enabled, LocationPermissionState.Fine, true)]
    [InlineData(LocationFixState.Fresh, SystemLocationState.Disabled, LocationPermissionState.Fine, false)]
    [InlineData(LocationFixState.Fresh, SystemLocationState.Unknown, LocationPermissionState.Fine, true)]
    [InlineData(LocationFixState.Fresh, SystemLocationState.Enabled, LocationPermissionState.Denied, false)]
    [InlineData(LocationFixState.Fresh, SystemLocationState.Enabled, LocationPermissionState.PermanentlyDenied, false)]
    public async Task AndroidGpsCenterHidesWhenLocationIsNoLongerTracked(
        LocationFixState fix, SystemLocationState system, LocationPermissionState permission, bool enabled)
    {
        UiLocationService location = new();
        using LocationController controller = new(location, new UiHeadingService(), new UiLocationPreferences());
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = CreateMap(tracking);
        MapOverlayControlsView overlay = new() { ViewModel = viewModel };
        Window window = new() { Content = overlay, Width = 360, Height = 640 };
        window.Show();
        await tracking.SetLocationEnabledAsync(true);
        location.Emit(new LocationMeasurement(TestData.P(0, 0), 5, DateTimeOffset.UtcNow));
        location.EmitState(LocationServiceState.Enabled with
        {
            IsSearching = false,
            FixState = LocationFixState.Fresh,
            Permission = LocationPermissionState.Approximate
        });
        Button button = overlay.FindControl<Button>("LocationButton")!;
        Assert.True(button.IsEffectivelyVisible);

        location.EmitState(new(enabled, permission, system, fix != LocationFixState.Fresh, FixState: fix));

        Assert.False(button.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(320, 640)]
    [InlineData(360, 740)]
    [InlineData(393, 740)]
    [InlineData(420, 740)]
    [InlineData(740, 360)]
    [InlineData(740, 248)]
    public async Task AndroidColumnReflowsWithGpsAndKeepsControlsSeparate(double width, double height)
    {
        UiLocationService location = new();
        using LocationController controller = new(location, new UiHeadingService(), new UiLocationPreferences());
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = CreateMap(tracking);
        MapView view = new((control, bounds) => new CableRoutePlanner.UI.MapAdapters.MapsuiMapAdapter(control, bounds))
        {
            ViewModel = viewModel
        };
        using Mapsui.UI.Avalonia.MapControl mapLifetime = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        MapOverlayControlsView overlay = view.FindControl<MapOverlayControlsView>("MapOverlay")!;
        overlay.SetAndroidLayout(true);
        Window window = new() { Content = view, Width = width, Height = height };
        window.Show();
        Button north = overlay.FindControl<Button>("NorthButton")!;
        Button gps = overlay.FindControl<Button>("LocationButton")!;
        ToggleButton mode = overlay.FindControl<ToggleButton>("AndroidAddPointMode")!;
        Control information = overlay.FindControl<Border>("MapInformation")!;
        Button search = overlay.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OpenPlaceSearch");
        Assert.False(overlay.FindControl<ToggleButton>("AddPointMode")!.IsEffectivelyVisible);
        Assert.Equal("Добавлять точки касанием карты", AutomationProperties.GetName(mode));

        // Off -> searching -> fresh fix -> stale -> fresh -> off. Every transition
        // goes through the real controller and bindings, never a visibility override.
        AssertColumn(false);
        await tracking.SetLocationEnabledAsync(true);
        AssertColumn(false);
        location.Emit(new LocationMeasurement(TestData.P(0, 0), 5, DateTimeOffset.UtcNow));
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Fresh });
        AssertColumn(true);
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Stale });
        AssertColumn(false);
        location.Emit(new LocationMeasurement(TestData.P(0, 0), 5, DateTimeOffset.UtcNow));
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Fresh });
        AssertColumn(true);
        await tracking.SetLocationEnabledAsync(false);
        AssertColumn(false);

        await viewModel.Search.Open.Execute().ToTask();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(mode.IsEffectivelyVisible);
        Assert.False(information.IsEffectivelyVisible);
        TextBox query = overlay.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PlaceQuery");
        Assert.True(query.IsEffectivelyVisible);
        Assert.True(BoundsInView(query, view).Right <= BoundsInView(north, view).Left);
        await viewModel.Search.Close.Execute().ToTask();
        AssertColumn(false);

        // Expanded sheet must leave the whole column above its upper edge.
        view.FindControl<Border>("SheetHandleButton")!.Focus();
        window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
        AssertColumn(false);
        await tracking.SetLocationEnabledAsync(true);
        location.Emit(new LocationMeasurement(TestData.P(0, 0), 5, DateTimeOffset.UtcNow));
        location.EmitState(LocationServiceState.Enabled with { IsSearching = false, FixState = LocationFixState.Fresh });
        AssertColumn(true);
        location.Emit(new LocationMeasurement(TestData.P(20000, 20000), 5, DateTimeOffset.UtcNow));
        AssertColumn(true);
        Border notices = overlay.FindControl<Border>("MapNotices")!;
        Assert.True(notices.IsEffectivelyVisible);
        Assert.True(BoundsInView(notices, view).Right <= BoundsInView(north, view).Left);
        window.Close();

        void AssertColumn(bool gpsVisible)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Rect northBounds = BoundsInView(north, view);
            Rect modeBounds = BoundsInView(mode, view);
            Rect informationBounds = BoundsInView(information, view);
            Rect searchBounds = BoundsInView(search, view);
            Assert.True(mode.IsEffectivelyVisible);
            Assert.Equal(gpsVisible, gps.IsEffectivelyVisible);
            Assert.Equal(new Size(48, 48), northBounds.Size);
            Assert.Equal(northBounds.Size, modeBounds.Size);
            Assert.Equal(north.CornerRadius, mode.CornerRadius);
            Assert.Equal(northBounds.Left, modeBounds.Left);
            Assert.Equal(searchBounds.Top, northBounds.Top);
            Assert.True(searchBounds.Right + 8 <= informationBounds.Left);
            Assert.True(informationBounds.Right + 8 <= northBounds.Left);
            Assert.InRange(Math.Abs(width / 2 - informationBounds.Center.X), 0, 0.5);
            if (gpsVisible)
            {
                Rect gpsBounds = BoundsInView(gps, view);
                Assert.Equal(northBounds.Size, gpsBounds.Size);
                Assert.Equal(northBounds.Left, gpsBounds.Left);
                Assert.Equal(northBounds.Bottom + 8, gpsBounds.Top);
                Assert.Equal(gpsBounds.Bottom + 8, modeBounds.Top);
            }
            else
            {
                Assert.Equal(northBounds.Bottom + 8, modeBounds.Top);
            }
            Assert.True(modeBounds.Bottom <= overlay.Bounds.Height);
            Rect handleBounds = BoundsInView(view.FindControl<Border>("SheetHandleButton")!, view);
            Assert.True(handleBounds.Bottom <= height);
            Assert.True(modeBounds.Bottom <= BoundsInView(view.FindControl<Border>("SidePanel")!, view).Top
                || !view.FindControl<Border>("SheetHandleButton")!.IsVisible);
        }
    }

    [AvaloniaFact]
    public async Task AndroidPointButtonTogglesModeAndContrastingVectorIconThroughTouch()
    {
        using LocationController controller = CreateController();
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = CreateMap(tracking);
        MapOverlayControlsView overlay = new() { ViewModel = viewModel };
        overlay.SetAndroidLayout(true);
        Window window = new() { Content = overlay, Width = 393, Height = 740 };
        window.Show();
        ToggleButton mode = overlay.FindControl<ToggleButton>("AndroidAddPointMode")!;
        Avalonia.Controls.Shapes.Path icon = Assert.Single(mode.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>());
        ContentPresenter face = mode.GetVisualDescendants().OfType<ContentPresenter>()
            .Single(presenter => presenter.Name == "PART_ContentPresenter");
        Assert.True(viewModel.AddMode);
        Assert.Equal(Color.Parse("#176B55"), Assert.IsType<SolidColorBrush>(face.Background).Color);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(icon.Stroke).Color);
        using HeadlessTouch touch = new(window);
        Point target = await touch.TargetAsync(mode);
        touch.Send(RawPointerEventType.TouchBegin, target);
        touch.Send(RawPointerEventType.TouchEnd, target);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(viewModel.AddMode);
        Assert.False(mode.IsChecked);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(face.Background).Color);
        Assert.Equal(Color.Parse("#176B55"), Assert.IsType<SolidColorBrush>(icon.Stroke).Color);
        touch.Send(RawPointerEventType.TouchBegin, target);
        touch.Send(RawPointerEventType.TouchEnd, target);
        Assert.True(viewModel.AddMode);
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(360)]
    [InlineData(1280)]
    public async Task WindowsKeepsLeftPointButtonWithFullText(double width)
    {
        using LocationController controller = CreateController();
        using TrackingViewModel tracking = new(controller, new UiTrackingSessions());
        using MapViewModel viewModel = CreateMap(tracking);
        MapOverlayControlsView overlay = new() { ViewModel = viewModel };
        overlay.SetAndroidLayout(false);
        Window window = new() { Content = overlay, Width = width, Height = 740 };
        window.Show();
        ToggleButton mode = overlay.FindControl<ToggleButton>("AddPointMode")!;
        Assert.True(mode.IsEffectivelyVisible);
        Assert.False(overlay.FindControl<ToggleButton>("AndroidAddPointMode")!.IsEffectivelyVisible);
        Rect modeBounds = BoundsInView(mode, overlay);
        Assert.Equal(width < 600 ? 8 : 14, modeBounds.Left);
        TextBlock label = overlay.FindControl<TextBlock>("AddModeLabel")!;
        Assert.True(label.IsEffectivelyVisible);
        Assert.Equal(OperatingSystem.IsWindows() ? "Ставить точки касанием" : "Точки касанием", label.Text);
        if (OperatingSystem.IsWindows())
        {
            Rect labelBounds = BoundsInView(label, overlay);
            Assert.InRange(labelBounds.Right, modeBounds.Left, modeBounds.Right);
        }
        else
        {
            Assert.Equal(168, modeBounds.Width);
        }
        using HeadlessTouch touch = new(window);
        Point target = await touch.TargetAsync(mode);
        touch.Send(RawPointerEventType.TouchBegin, target);
        touch.Send(RawPointerEventType.TouchEnd, target);
        Assert.False(viewModel.AddMode);
        Assert.Contains(mode.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "Обзор карты");
        Assert.Contains(mode.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>(), icon => icon.IsEffectivelyVisible);
        window.Close();
    }

    private static Rect BoundsInView(Control control, Control view) =>
        new(control.TranslatePoint(default, view)!.Value, control.Bounds.Size);

    private static MapViewModel CreateMap(ITrackingViewModel tracking) => TestData.CreateMapViewModel(
        new NavigationHost(), new PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
        new MapAreaLoader(new MemoryData()), new MemorySettings(), new MemoryClipboard(), tracking);

    private static LocationController CreateController() => new(
        new UiLocationService(),
        new UiHeadingService(),
        new UiLocationPreferences());

    private sealed class UiLocationService : ILocationService
    {
        public bool IsSupported => true;
        public LocationServiceState State { get; private set; } = LocationServiceState.Disabled;
        public IObservable<LocationMeasurement> Measurements { get; } = new Subject<LocationMeasurement>();
        public IObservable<LocationServiceState> States { get; } = new Subject<LocationServiceState>();
        public Task<LocationServiceState> EnableAsync(CancellationToken cancellationToken)
        {
            State = LocationServiceState.Enabled;
            return Task.FromResult(State);
        }

        public Task<LocationServiceState> RestoreAsync(CancellationToken cancellationToken) =>
            Task.FromResult(State);
        public void Disable() => State = LocationServiceState.Disabled;
        public void PauseUpdates() { }
        public void ResumeUpdates() { }
        public void OpenSystemSettings() { }
        public void Emit(LocationMeasurement measurement) =>
            ((Subject<LocationMeasurement>)Measurements).OnNext(measurement);
        public void EmitState(LocationServiceState state)
        {
            State = state;
            ((Subject<LocationServiceState>)States).OnNext(state);
        }
        public void Dispose() { }
    }

    private sealed class UiHeadingService : IHeadingService
    {
        public bool IsSupported => false;
        public IObservable<HeadingMeasurement> Measurements { get; } = new Subject<HeadingMeasurement>();
        public void PauseUpdates() { }
        public void ResumeUpdates() { }
        public void Dispose() { }
    }

    private sealed class UiLocationPreferences : ILocationPreferencesStore
    {
        public LocationPreferences Load() => new();
        public void Save(LocationPreferences preferences) { }
    }

    private sealed class UiTrackingSessions : ITrackingSessionStore
    {
        public RouteProgressSnapshot? Load() => null;
        public void Save(RouteProgressSnapshot snapshot) { }
        public void Clear() { }
    }
}
