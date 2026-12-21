using Avalonia.Headless.XUnit;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MapRouteStyleTests
{
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void OnlyAirCrossingSpansArePurpleDashedAndGroundRemainsBlue(int crossingCount)
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new(-1, -1, 1, 1));
        // Deliberately store the contacts in reverse route order.
        ConceptualRoadCrossing[] crossings = Enumerable.Range(1, crossingCount)
            .Reverse().Select(index => Crossing(new(0, index * 0.001))).ToArray();
        RouteAlternative route = Route(crossings);

        adapter.SetRoutes([route], route.Id);

        GeometryFeature[] features = Features(control);
        Assert.Equal(crossingCount * 2 + 1, features.Length);
        LineString complete = new(route.Geometry.Select(MapsuiMapAdapter.Project).ToArray());
        Assert.Equal(complete.Length, features.Sum(feature => feature.Geometry!.Length), 6);
        Assert.Equal(complete.Coordinates[0], features[0].Geometry!.Coordinates[0]);
        Assert.Equal(complete.Coordinates[^1], features[^1].Geometry!.Coordinates[^1]);
        for (int index = 0; index < features.Length; index++)
        {
            GeometryFeature feature = features[index];
            bool overhead = index % 2 == 1;
            Pen pen = Assert.Single(feature.Styles.OfType<VectorStyle>()).Line!;
            Assert.Equal(overhead ? PenStyle.Dash : PenStyle.Solid, pen.PenStyle);
            Assert.Equal(overhead ? new Color(101, 64, 127) : new Color(26, 111, 210), pen.Color);
            Assert.Equal(route.Id.ToString(), feature["route_id"]);
            if (overhead)
            {
                Assert.Equal(16, feature.Geometry!.Length, 4);
                GeoCoordinate contact = new(0, ((index + 1) / 2) * 0.001);
                Assert.True(feature.Geometry!.Covers(new Point(MapsuiMapAdapter.Project(contact))));
            }
            if (index > 0)
            {
                Assert.Equal(features[index - 1].Geometry!.Coordinates[^1], feature.Geometry!.Coordinates[0]);
            }
        }
    }

    [AvaloniaFact]
    public void NearbyAirCrossingsShareOneSpanAndRouteSelectionClearsOldStyles()
    {
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, new(-1, -1, 1, 1));
        RouteAlternative overhead = Route([Crossing(new(0, 0.001)), Crossing(new(0, 0.00101))]);
        RouteAlternative ground = Route([]);

        adapter.SetRoutes([overhead, ground], overhead.Id);

        GeometryFeature[] mixed = Features(control);
        Assert.Equal(3, mixed.Length);
        Assert.Single(mixed, feature => Assert.Single(feature.Styles.OfType<VectorStyle>()).Line!.PenStyle == PenStyle.Dash);
        LineString complete = new(overhead.Geometry.Select(MapsuiMapAdapter.Project).ToArray());
        Assert.Equal(complete.Length, mixed.Sum(feature => feature.Geometry!.Length), 6);

        adapter.SetRoutes([overhead, ground], ground.Id);

        GeometryFeature selected = Assert.Single(Features(control));
        Pen selectedPen = Assert.Single(selected.Styles.OfType<VectorStyle>()).Line!;
        Assert.Equal(PenStyle.Solid, selectedPen.PenStyle);
        Assert.Equal(new Color(26, 111, 210), selectedPen.Color);
        Assert.Equal(ground.Id.ToString(), selected["route_id"]);

        adapter.SetRoutes([], null);
        Assert.Empty(Features(control));
    }

    private static GeometryFeature[] Features(Mapsui.UI.Avalonia.MapControl control) =>
        Assert.Single(control.Map.Layers.OfType<MemoryLayer>(), layer => layer.Name == "Маршруты")
            .Features.Cast<GeometryFeature>().ToArray();

    private static RouteAlternative Route(IReadOnlyList<ConceptualRoadCrossing> crossings) =>
        new(Guid.NewGuid(), "Route", [new(0, 0), new(0, 0.0015), new(0, 0.003)],
            new(334, 0, 334, crossings.Count, 0, 0, 334, null, ProposedOverheadCrossings: crossings.Count),
            ConceptualCrossings: crossings);

    private static ConceptualRoadCrossing Crossing(GeoCoordinate location) =>
        new(new(1, "way/test", [new(-0.001, location.Longitude), new(0.001, location.Longitude)],
                EnclosureReason.RoadAfterConventionalSearch, ConceptualCrossingTests.Ring().RoadAttributes!), location);
}
