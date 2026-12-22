using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.ViewModels;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class CanopyRouteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatedClearingUsesAndMeasuresOnlyTheDenseBandInEitherDirection(bool reverse)
    {
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Clearing());
        GeoCoordinate[] endpoints = [TestData.P(30, 250), TestData.P(250, 250)];
        if (reverse)
        {
            Array.Reverse(endpoints);
        }

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(endpoints, TestData.Options, default);

        Assert.NotEmpty(routes);
        foreach (RouteAlternative route in routes)
        {
            Assert.Equal(endpoints[0], route.Geometry[0]);
            Assert.Equal(endpoints[1], route.Geometry[^1]);
            Assert.InRange(route.Metrics.ForestMetres, 24.9, 25.1);
            Assert.Equal(route.Metrics.ForestMetres, route.Metrics.DenseForestMetres);
        }
    }

    [Fact]
    public async Task PointsInsideSameClearingStayConnected()
    {
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Clearing());
        GeoCoordinate[] points = [TestData.P(220, 250), TestData.P(280, 250)];

        IReadOnlyList<RouteAlternative> result = await planner.PlanAsync(points, TestData.Options, default);

        RouteAlternative route = Assert.Single(result);
        Assert.False(route.IsConceptual);
        Assert.InRange(route.Metrics.LengthMetres, 59.9, 60.1);
        Assert.Equal(0, route.Metrics.ForestMetres);
    }

    [Fact]
    public async Task ManySeparateCanopyPatchesLeaveRoomForVerifiedRoadCrossing()
    {
        MapFeature barrier = TestData.Line(1, TerrainKind.Road, (85, 0), (85, 700)) with
        {
            RoadAttributes = new("way/1", RoadSurface.Unknown, null, RoadDirection.Unknown,
                null, null, null, null, [], "{\"highway\":\"service\"}")
        };
        MapFeature[] trees = Enumerable.Range(0, 255).Select(i =>
        {
            double x = 110 + 16 * (i % 15);
            double y = 295 + 15 * (i / 15);
            return TestData.Polygon(i + 2, TerrainKind.DenseForest, x, y, x + 6, y + 6);
        }).ToArray();
        IRoutePlanner planner = ConceptualCrossingTests.Planner([barrier, .. trees]);
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(360, 250)];

        IReadOnlyList<RouteAlternative> result = await planner.PlanAsync(points, TestData.Options with { MaxNodes = 1000 }, default);

        RouteAlternative route = Assert.Single(result);
        Assert.True(route.IsConceptual);
        Assert.Equal(1, route.Metrics.RoadCrossings);
        Assert.Equal(1, Assert.Single(route.ConceptualCrossings!).Witness.RoadId);
        Assert.Equal(0, route.Metrics.ForestMetres);
        route.ValidateConceptualCrossings();
    }

    [Fact]
    public async Task GapInBoundaryKeepsTheDirectRouteOpen()
    {
        WKBReader reader = new();
        MapFeature dense = Clearing();
        Geometry gap = reader.Read(TestData.Polygon(52, TerrainKind.DenseForest, 150, 230, 220, 270).Wkb);
        Geometry open = reader.Read(dense.Wkb).Difference(gap);
        IRoutePlanner planner = TestData.Planner(dense with { Wkb = open.AsBinary() });
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(250, 250)];

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(points, TestData.Options, default);

        RouteAlternative route = Assert.Single(routes);
        Assert.Equal(points, route.Geometry);
        Assert.Equal(0, route.Metrics.ForestMetres);
    }

    [Fact]
    public async Task DisconnectedCanopyPartsCountOnlyTheTwoCrossedIntervals()
    {
        MapFeature first = TestData.Polygon(2, TerrainKind.OpenCanopyForest, 70, 205, 110, 295);
        MapFeature second = TestData.Polygon(3, TerrainKind.OpenCanopyForest, 160, 205, 215, 295);
        MapFeature distant = TestData.Polygon(4, TerrainKind.OpenCanopyForest, 90, 340, 180, 400);
        WKBReader reader = new();
        MultiPolygon forest = new([(Polygon)reader.Read(first.Wkb), (Polygon)reader.Read(second.Wkb), (Polygon)reader.Read(distant.Wkb)]);
        IRoutePlanner planner = TestData.Planner(first with { Wkb = forest.AsBinary() });
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(360, 250)];

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(points, TestData.Options, default);

        RouteAlternative route = Assert.Single(routes);
        Assert.Equal(points, route.Geometry);
        Assert.InRange(route.Metrics.ForestMetres, 94.9, 95.1);
    }

    [Fact]
    public async Task DenseWaypointCanBePlacedAndItsDistanceSurvivesReopening()
    {
        using TemporaryDirectory folder = new();
        string path = Path.Combine(folder.DirectoryPath, "routes.json");
        MapFeature dense = TestData.Polygon(1, TerrainKind.DenseForest, 90, 180, 240, 300);
        MapFeature open = TestData.Polygon(2, TerrainKind.OpenCanopyForest, 240, 180, 290, 300);
        GeoCoordinate[] points = [TestData.P(180, 250), TestData.P(360, 250)];
        GeodataPointPlacementValidator validator = new(ConceptualCrossingTests.Repository(dense, open));
        await validator.ValidateAsync(points[0], default);
        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(dense, open).PlanAsync(points, TestData.Options, default);
        RouteAlternative direct = Assert.Single(routes, route => route.Geometry.Count == 2);
        SavedRoute saved = new(Guid.NewGuid(), "Лес", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), points[0]), new(Guid.NewGuid(), points[1])], routes, direct.Id, TestData.Options);

        new JsonSavedRouteStore(path).Add(saved);
        SavedRoute restored = new JsonSavedRouteStore(path).Read(saved.Id);

        RouteAlternative selected = Assert.Single(restored.Alternatives, route => route.Id == restored.SelectedAlternativeId);
        Assert.InRange(selected.Metrics.ForestMetres, 109.9, 110.1);
        Assert.InRange(selected.Metrics.DenseForestMetres, 59.9, 60.1);
        Assert.Contains("Густой лес: 60 м из 110 м леса", RouteMetricsFormatter.Format(selected, restored.Options), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DenseFallbackStillRespectsTheLengthLimit()
    {
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(250, 250)];
        RoutingOptions options = TestData.Options with { MaxRouteLengthMetres = 150 };

        PlanningException failure = await Assert.ThrowsAsync<PlanningException>(() =>
            TestData.Planner(Clearing()).PlanAsync(points, options, default));

        Assert.Equal(PlanningErrorReason.RouteLengthLimitExceeded, failure.Reason);
    }

    [Fact]
    public async Task ForestWallWithoutAnInteriorRingOpensOnlyAfterDetoursFail()
    {
        MapFeature wall = TestData.Polygon(1, TerrainKind.DenseForest, 120, -100, 155, 900);
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(250, 250)];

        IReadOnlyList<RouteAlternative> routes = await ConceptualCrossingTests.Planner(wall)
            .PlanAsync(points, TestData.Options, default);

        Assert.NotEmpty(routes);
        Assert.All(routes, route => Assert.InRange(route.Metrics.DenseForestMetres, 34.9, 35.1));
    }

    [Fact]
    public async Task OverlappingDenseAreasAreCountedOnceOnTheReturnedLine()
    {
        MapFeature west = TestData.Polygon(1, TerrainKind.DenseForest, 30, 180, 180, 320);
        MapFeature east = TestData.Polygon(2, TerrainKind.DenseForest, 140, 170, 240, 300);
        GeoCoordinate[] points = [TestData.P(100, 250), TestData.P(380, 250)];

        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(west, east)
            .PlanAsync(points, TestData.Options, default);

        RouteAlternative direct = Assert.Single(routes, route => route.Geometry.Count == 2);
        Assert.InRange(direct.Metrics.DenseForestMetres, 139.9, 140.1);
        Assert.Equal(direct.Metrics.DenseForestMetres, direct.Metrics.ForestMetres);
    }

    [Fact]
    public async Task DenseForestCannotGrantPassageThroughAWaterBarrier()
    {
        MapFeature wall = TestData.Polygon(1, TerrainKind.Lake, 100, -100, 120, 900);
        GeoCoordinate[] points = [TestData.P(30, 250), TestData.P(250, 250)];

        PlanningException failure = await Assert.ThrowsAsync<PlanningException>(() =>
            ConceptualCrossingTests.Planner(wall, Clearing()).PlanAsync(points, TestData.Options, default));

        Assert.Equal(PlanningErrorReason.NoRouteInSearchArea, failure.Reason);
    }

    private static MapFeature Clearing()
    {
        MapFeature forest = TestData.Polygon(50, TerrainKind.DenseForest, 175, 175, 325, 325);
        WKBReader reader = new();
        Geometry shell = reader.Read(forest.Wkb);
        Geometry opening = reader.Read(TestData.Polygon(51, TerrainKind.DenseForest, 200, 200, 300, 300).Wkb);
        return forest with { Wkb = shell.Difference(opening).AsBinary() };
    }
}
