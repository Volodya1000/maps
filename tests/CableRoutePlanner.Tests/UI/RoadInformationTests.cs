using System.Reactive.Disposables;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Extensions;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RoadInformationTests
{
    [Theory]
    [InlineData("", false, "")]
    [InlineData(" ", false, "")]
    [InlineData("Дорога", false, "")]
    [InlineData("улица Лесная", false, "улица Лесная")]
    [InlineData("", true, "")]
    [InlineData("Дорога", true, "")]
    [InlineData("улица Лесная", true, "улица Лесная")]
    public void CardWithoutKnownAttributesShowsOnlyMeaningfulName(string name, bool hasAttributes, string expected)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 0), (100, 200)) with
        {
            Name = name,
            RoadAttributes = hasAttributes
                ? new("way/12", RoadSurface.Unknown, null, RoadDirection.Unknown, null, null, null, null, [], "{}")
                : null
        };

        Assert.Equal(expected, RoadInformationFormatter.Format(road));
    }

    [Theory]
    [InlineData(RoadSurface.Dirt, "earth", null, "Покрытие: грунт")]
    [InlineData(RoadSurface.Unknown, null, 2, "Всего полос: 2")]
    [InlineData(RoadSurface.Other, null, null, "")]
    [InlineData(RoadSurface.Other, " ", null, "")]
    public void CardOmitsMissingSurfaceAndLaneCount(RoadSurface surface, string? value, int? total, string expected)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 0), (100, 200)) with
        {
            Name = "",
            RoadAttributes = new("way/12", surface, value, RoadDirection.Unknown, total, null, null, null, [], "{}")
        };

        Assert.Equal(expected.Length == 0 ? "" : string.Join(Environment.NewLine, "Дорога", expected), RoadInformationFormatter.Format(road));
    }

    [Fact]
    public void CardKeepsConflictInformationWithoutKnownSurfaceOrLaneCount()
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 0), (100, 200)) with
        {
            Name = "",
            RoadAttributes = new("way/12", RoadSurface.Unknown, null, RoadDirection.Unknown, null, null, null, null, ["lanes"], "{}")
        };

        Assert.Equal(string.Join(Environment.NewLine, "Дорога", "Есть противоречия в атрибутах"), RoadInformationFormatter.Format(road));
    }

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

    [AvaloniaFact]
    public async Task RoadCardStaysAtBottomWithoutCoveringMapControls()
    {
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData()), new MemorySettings(), new MemoryClipboard());
        MapView view = new((control, bounds) => new MapsuiMapAdapter(control, bounds)) { ViewModel = vm };
        using Mapsui.UI.Avalonia.MapControl mapControlLifetime = view.FindControl<Mapsui.UI.Avalonia.MapControl>("MapControl")!;
        Window window = new() { Content = view, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            vm.RoadInformation = "Песчаная дорога";
            await HeadlessTouch.UntilAsync(() => view.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text == vm.RoadInformation && text.Bounds.Height > 0), "Road card was not laid out.");
            TextBlock cardText = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == vm.RoadInformation);
            Border card = cardText.GetVisualAncestors().OfType<Border>().First();
            Point position = card.TranslatePoint(default, view)!.Value;
            Assert.InRange(card.Bounds.Height, 1, 210);
            Assert.True(position.Y > view.Bounds.Height / 2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(RoadSurface.Dirt, "грунт")]
    [InlineData(RoadSurface.Sand, "песок")]
    [InlineData(RoadSurface.Unknown, "")]
    public async Task TappingRoadUpdatesItsCardWithoutAddingAWaypoint(RoadSurface surface, string label)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 20), (100, 250)) with
        {
            Name = surface == RoadSurface.Unknown ? "" : "fixture",
            RoadAttributes = new("way/12", surface, surface.ToString(), RoadDirection.Both,
                surface == RoadSurface.Unknown ? null : 3, 1, 1, 1, [], "{}")
        };
        string expected = surface == RoadSurface.Unknown ? ""
            : string.Join(Environment.NewLine, "fixture", "Покрытие: " + label, "Всего полос: 3");
        using MapViewModel vm = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(road), TestData.AllowAllValidator),
            new MapAreaLoader(new MemoryData(road)), new MemorySettings(), new MemoryClipboard());
        vm.AddMode = false;
        vm.RoadInformation = "Предыдущая дорога";
        using var control = new Mapsui.UI.Avalonia.MapControl();
        Window window = new() { Content = control, Width = 900, Height = 600 };
        window.Show();
        try
        {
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
            await HeadlessTouch.UntilAsync(() => string.Equals(vm.RoadInformation, expected, StringComparison.Ordinal), "Road card was not updated.");
            Assert.Empty(vm.Points);
            Assert.Equal(expected, vm.RoadInformation);
            Assert.Equal(surface != RoadSurface.Unknown, vm.HasRoadInformation);
        }
        finally
        {
            window.Close();
        }
    }
}
