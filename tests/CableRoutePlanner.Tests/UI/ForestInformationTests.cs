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
using Xunit;
using Point = Avalonia.Point;

namespace CableRoutePlanner.Tests;

public sealed class ForestInformationTests
{
    [AvaloniaTheory]
    [InlineData(false, 1100, 1, "Лиственный лес", true)]
    [InlineData(true, 390, 2, "Хвойный лес", true)]
    [InlineData(true, 390, 3, "Смешанный лес", true)]
    [InlineData(false, 1100, 0, null, true)]
    [InlineData(true, 390, 99, null, true)]
    [InlineData(false, 1100, 1, "Лиственный лес", false)]
    [InlineData(true, 390, 2, "Хвойный лес", false)]
    public async Task LabelsAreVisibleByDefaultWithoutToggleAndOrdinaryMouseOrTouchStillAdds(bool touchInput, double width, int leafType, string? expected, bool addMode)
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
            Assert.Null(view.FindControl<CheckBox>("ForestInspectionToggle"));
            Assert.Null(view.FindControl<TextBlock>("ForestTypeValue"));
            using HeadlessTouch touch = new(window);
            NetTopologySuite.Geometries.Coordinate center = MapsuiMapAdapter.Project(TestData.P(200, 200));
            map.Map.Navigator.CenterOnAndZoomTo(new MPoint(center.X, center.Y), 1);
            HeadlessTouch.Present();
            Point mapPoint = map.TranslatePoint(new Point(map.Bounds.Width / 2, map.Bounds.Height / 2), window)!.Value;
            MapAnnotationLayer labels = Assert.Single(map.Map.Layers.OfType<MapAnnotationLayer>());
            MRect extent = new(center.X - 300, center.Y - 300, center.X + 300, center.Y + 300);
            _ = await MapAnnotationRenderingTests.LoadOverlayAsync(labels, new(new MSection(extent, 1)));
            if (expected is not null)
            {
                await HeadlessTouch.UntilAsync(() => ForestLabelTests.Texts(labels.GetFeatures(extent, 1)).Contains(expected, StringComparer.Ordinal),
                    "The default forest label did not appear on the activated map.");
            }
            Assert.Equal(expected is null ? [] : new[] { expected }, ForestLabelTests.Texts(labels.GetFeatures(extent, 1)));
            Assert.Empty(vm.Points);
            Assert.Empty(vm.Alternatives);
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
