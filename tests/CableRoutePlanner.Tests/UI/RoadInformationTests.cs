using System.Reactive.Disposables;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Raw;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Extensions;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RoadInformationTests
{
    [Theory]
    [InlineData(RoadSurface.Dirt, "earth", "грунт")]
    [InlineData(RoadSurface.Sand, "sand", "песок")]
    [InlineData(RoadSurface.Other, "gravel", "гравий")]
    [InlineData(RoadSurface.Other, "unpaved", "без твёрдого покрытия")]
    public void CardShowsSurfaceAndTotalWithoutDirectionOrLaneBreakdown(RoadSurface surface, string value, string label)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 0), (100, 200)) with
        {
            RoadAttributes = new("way/12", surface, value, RoadDirection.Backward, 2, null, null, null, [], "{}")
        };
        string text = RoadInformationFormatter.Format(road);
        Assert.Equal(string.Join(Environment.NewLine, "fixture", "Покрытие: " + label, "Всего полос: 2"), text);
    }

    [AvaloniaTheory]
    [InlineData(RoadSurface.Dirt, "грунт")]
    [InlineData(RoadSurface.Sand, "песок")]
    public async Task TappingRoadPublishesItsCardWithoutAddingAWaypoint(RoadSurface surface, string label)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 20), (100, 250)) with
        {
            RoadAttributes = new("way/12", surface, surface.ToString(), RoadDirection.Both, 3, 1, 1, 1, [], "{}")
        };
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(road), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData(road)), new MemorySettings(), new MemoryClipboard());
        vm.AddMode = false;
        using var control = new Mapsui.UI.Avalonia.MapControl();
        Window window = new() { Content = control, Width = 900, Height = 600 };
        window.Show();
        using MapsuiMapAdapter adapter = new(control, vm.DataInfo.Bounds);
        using CompositeDisposable bindings = new();
        MapGestureBindings.Bind(vm, adapter, bindings);
        adapter.InitializeViewport();
        await adapter.SetFeaturesAsync([road]);
        adapter.SetAddMode(false);
        HeadlessTouch.Present();
        NetTopologySuite.Geometries.Coordinate centre = MapsuiMapAdapter.Project(TestData.P(100, 140));
        control.Map.Navigator.CenterOnAndZoomTo(new MPoint(centre.X, centre.Y), 1);
        HeadlessTouch.Present();
        MPoint pixel = control.Map.Navigator.Viewport.WorldToScreen(centre.X, centre.Y);
        using HeadlessTouch touch = new(window);
        touch.Send(RawPointerEventType.TouchBegin, new(pixel.X, pixel.Y));
        touch.Send(RawPointerEventType.TouchEnd, new(pixel.X, pixel.Y));
        await HeadlessTouch.UntilAsync(() => vm.RoadInformation.Contains(label, StringComparison.Ordinal), "Road card was not shown.");
        Assert.Empty(vm.Points);
        Assert.Equal(string.Join(Environment.NewLine, "fixture", "Покрытие: " + label, "Всего полос: 3"), vm.RoadInformation);
        window.Close();
    }
}
