using Avalonia;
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
using Mapsui.Extensions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;
using Point = Avalonia.Point;

namespace CableRoutePlanner.Tests;

public sealed class ForestInformationTests
{
    [AvaloniaFact]
    public async Task InspectionUsesSourceMultipolygonAndExcludesItsHoleAndOutside()
    {
        Polygon outer = (Polygon)new WKBReader().Read(TestData.Polygon(1, TerrainKind.Forest, 0, 0, 400, 400).Wkb);
        Polygon hole = (Polygon)new WKBReader().Read(TestData.Polygon(1, TerrainKind.Forest, 100, 100, 200, 200).Wkb);
        Polygon second = (Polygon)new WKBReader().Read(TestData.Polygon(1, TerrainKind.Forest, 500, 0, 600, 100).Wkb);
        GeometryFactory factory = new();
        MultiPolygon geometry = factory.CreateMultiPolygon([factory.CreatePolygon(factory.CreateLinearRing(outer.ExteriorRing.Coordinates),
            [factory.CreateLinearRing(hole.ExteriorRing.Coordinates)]), second]);
        MapFeature source = new(1, TerrainKind.Forest, new WKBWriter().Write(geometry), "synthetic")
        { ForestAttributes = new(ForestLeafType.Mixed, "relation/10") };
        MemoryData repository = new(source)
        {
            Info = new MemoryData().Info with
            {
                Bounds = new(TestData.P(0, 0).Longitude, TestData.P(0, 0).Latitude,
                    TestData.P(700, 700).Longitude, TestData.P(700, 700).Latitude)
            }
        };
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        Assert.Same(source, await adapter.FindForestAsync(TestData.P(50, 50), default));
        Assert.Same(source, await adapter.FindForestAsync(TestData.P(550, 50), default));
        Assert.Null(await adapter.FindForestAsync(TestData.P(150, 150), default));
        Assert.Null(await adapter.FindForestAsync(TestData.P(450, 50), default));
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.FindForestAsync(TestData.P(50, 50), cancelled.Token));
    }

    [AvaloniaTheory]
    [InlineData(false, 1100, 1, "Лиственный", true)]
    [InlineData(true, 390, 2, "Хвойный", true)]
    [InlineData(true, 390, 3, "Смешанный", true)]
    [InlineData(false, 1100, 0, "нет данных", true)]
    [InlineData(true, 390, 99, "нет данных", true)]
    [InlineData(false, 1100, 1, "Лиственный", false)]
    [InlineData(true, 390, 2, "Хвойный", false)]
    public async Task InspectionShowsReportedTypeWithoutAddingPointsAndNormalTapStillAdds(bool touchInput, double width, int leafType, string expected, bool addMode)
    {
        MapFeature forest = TestData.Polygon(1, TerrainKind.Forest, 0, 0, 400, 400) with
        {
            ForestAttributes = leafType == 0 ? null : new((ForestLeafType)leafType, "way/1")
        };
        MemoryData data = new(forest);
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(forest), TestData.AllowAllValidator),
            new MapAreaLoader(data), new MemorySettings(), new MemoryClipboard());
        vm.AddMode = addMode;
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds, data)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl map = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = width, Height = 850 };
        window.Show();
        try
        {
            HeadlessTouch.Present();
            CheckBox? toggle = view.FindControl<CheckBox>("ForestInspectionToggle");
            Assert.NotNull(toggle);
            using HeadlessTouch touch = new(window);
            Point togglePoint = await touch.TargetAsync(toggle);
            Tap(togglePoint);
            Assert.True(toggle.IsChecked);
            NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(200, 200));
            map.Map.Navigator.CenterOnAndZoomTo(new MPoint(center.X, center.Y), 1);
            HeadlessTouch.Present();
            Point mapPoint = map.TranslatePoint(new Point(map.Bounds.Width / 2, map.Bounds.Height / 2), window)!.Value;
            Tap(mapPoint);
            TextBlock? value = view.FindControl<TextBlock>("ForestTypeValue");
            Assert.NotNull(value);
            await HeadlessTouch.UntilAsync(() => value.Text == expected, "Forest inspection did not publish the reported type.");
            Assert.Empty(vm.Points);
            Assert.Empty(vm.Alternatives);
            Assert.True(value.IsEffectivelyVisible);
            Tap(await touch.TargetAsync(toggle));
            Assert.False(toggle.IsChecked);
            if (!addMode)
            {
                Tap(mapPoint);
                Assert.Empty(vm.Points);
                vm.AddMode = true;
            }
            Tap(mapPoint);
            await HeadlessTouch.UntilAsync(() => vm.Points.Count == 1, "Normal map tap did not add a waypoint.");

            void Tap(Point point)
            {
                if (touchInput)
                {
                    touch.Send(RawPointerEventType.TouchBegin, point);
                    touch.Send(RawPointerEventType.TouchEnd, point);
                }
                else
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    HeadlessTouch.Present();
                }
            }
        }
        finally
        {
            window.Close();
        }
    }
}
