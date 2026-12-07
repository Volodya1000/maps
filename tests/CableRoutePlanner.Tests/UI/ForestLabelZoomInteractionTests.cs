using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Layers;
using NetTopologySuite.IO;
using Xunit;
using Point = Avalonia.Point;

namespace CableRoutePlanner.Tests;

public sealed class ForestLabelZoomInteractionTests
{
    [AvaloniaTheory]
    [InlineData(true, 390)]
    [InlineData(false, 1100)]
    public async Task OrdinaryZoomOutKeepsForestLabelWithoutASettingOrAddingWaypoints(bool touchInput, double width)
    {
        MapFeature forest = ForestLabelZoomTests.TaperedForest(ForestLeafType.Broadleaved);
        GeoCoordinate lower = TestData.P(-300, -300);
        GeoCoordinate upper = TestData.P(700, 500);
        MemoryData data = new(forest)
        {
            Info = new MemoryData().Info with { Bounds = new(lower.Longitude, lower.Latitude, upper.Longitude, upper.Latitude) }
        };
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(forest), TestData.AllowAllValidator), new MapAreaLoader(data),
            new MemorySettings(), new MemoryClipboard());
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds, data)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = 850 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            NetTopologySuite.Geometries.Point seed = new MercatorTransformer().Transform(new WKBReader().Read(forest.Wkb)).InteriorPoint;
            map.Map.Navigator.CenterOnAndZoomTo(new MPoint(seed.X, seed.Y), 0.29858214173896613, 0);
            HeadlessTouch.Present();
            MapAnnotationLayer labels = Assert.Single(map.Map.Layers.OfType<MapAnnotationLayer>());
            MRect extent = new(seed.X - 600, seed.Y - 600, seed.X + 600, seed.Y + 600);
            _ = await MapAnnotationRenderingTests.LoadOverlayAsync(labels, new(new MSection(extent, 0.3)));
            await HeadlessTouch.UntilAsync(() => VisibleLabel(), "Initial forest label was not ready.");
            Assert.Null(view.FindControl<CheckBox>("ForestInspectionToggle"));
            Button zoomOut = view.FindControl<MapOverlayControlsView>("MapOverlay")!.FindControl<Button>("ZoomOutButton")!;
            using HeadlessTouch touch = new(window);
            Point target = await touch.TargetAsync(zoomOut);
            if (touchInput)
            {
                touch.Send(RawPointerEventType.TouchBegin, target);
                touch.Send(RawPointerEventType.TouchEnd, target);
            }
            else
            {
                window.MouseDown(target, MouseButton.Left);
                window.MouseUp(target, MouseButton.Left);
            }
            await HeadlessTouch.UntilAsync(() => map.Map.Navigator.Viewport.Resolution > 0.59,
                "The actual zoom-out button did not change the map scale.");
            Assert.InRange(map.Map.Navigator.Viewport.Resolution, 0.59, 0.61);
            Assert.True(VisibleLabel());
            Assert.Empty(vm.Points);
            Assert.Empty(vm.Alternatives);

            bool VisibleLabel() => ForestLabelTests.Texts(labels.GetFeatures(extent, map.Map.Navigator.Viewport.Resolution))
                .Contains("Лиственный лес", StringComparer.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }
}
