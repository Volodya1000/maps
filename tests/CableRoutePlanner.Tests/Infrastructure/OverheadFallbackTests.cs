using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Routing;
using CableRoutePlanner.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class OverheadFallbackTests
{
    [Theory]
    [InlineData(53.946718, 27.502435, 53.946688, 27.502921, "way/63073246")]
    [InlineData(53.943613, 27.502893, 53.944128, 27.502835, "way/63073256")]
    public async Task PhoneScreenshotPairCrossesTheMappedRoad(double lat1, double lon1,
        double lat2, double lon2, string road)
    {
        GridRoutePlanner planner = new(new SqliteGeodataRepository(TestData.RealData), new GridGenerator(),
            new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        GeoCoordinate[] points = [new(lat1, lon1), new(lat2, lon2)];
        RouteAlternative route = Assert.Single(await planner.PlanAsync(points, new RoutingOptions(), default));
        Assert.Equal(road, Assert.Single(route.ConceptualCrossings!).Witness.SourceId);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.InRange(route.Geometry[0].DistanceTo(points[0]), 0, 0.01);
        Assert.InRange(route.Geometry[^1].DistanceTo(points[1]), 0, 0.01);
        route.ValidateConceptualCrossings();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiveCrossingsOnOneLegPreserveSeparateRoadsAndGroundAccess(bool sideRoad)
    {
        List<MapFeature> roads = Enumerable.Range(1, 5).Select(id => Road(id, 70 + 45 * id)).ToList();
        MapFeature spur = TestData.Line(6, TerrainKind.Road, (180, 140), (180, 185));
        if (sideRoad)
        {
            roads.Add(spur);
        }
        GeoCoordinate[] points = [TestData.P(80, 140), TestData.P(330, 140)];
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(roads.ToArray())
            .PlanAsync(points, TestData.Options, default));
        Assert.Equal(5, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, route.ConceptualCrossings!.Select(c => c.Witness.RoadId));
        if (sideRoad)
        {
            LineString geometry = new(route.Geometry.Select(p => new Coordinate(p.Longitude, p.Latitude)).ToArray());
            Assert.False(geometry.Intersects(new NetTopologySuite.IO.WKBReader().Read(spur.Wkb)));
        }
        route.ValidateConceptualCrossings();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SparseSearchBudgetCountsLocalGeometryAndPreservesIncompleteSearch(bool nearby)
    {
        Coordinate[] vertices = Enumerable.Range(0, 110000).Select(index =>
        {
            GeoCoordinate point = TestData.P(nearby ? 100 : 350,
                (nearby ? 200 : 500) + index * 0.00001);
            return new Coordinate(point.Longitude, point.Latitude);
        }).ToArray();
        MapFeature distant = Road(2, 350) with { Wkb = new LineString(vertices).AsBinary() };
        Task<IReadOnlyList<RouteAlternative>> build = ConceptualCrossingTests.Planner(Road(1, 220), distant).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);
        if (nearby)
        {
            PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => build);
            Assert.True(error.SearchWasIncomplete);
        }
        else
        {
            RouteAlternative route = Assert.Single(await build);
            Assert.True(route.IsConceptual);
            Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(25)]
    public async Task DecemberNineScreenshotWaypointsBuildOverheadRoute(double cellSize)
    {
        GeoCoordinate[] points =
        [
            new(53.943572, 27.502946), new(53.944128, 27.502737), new(53.945134, 27.504046),
            new(53.945272, 27.503032), new(53.946302, 27.503480)
        ];
        SqliteGeodataRepository repository = new(TestData.RealData);
        GridRoutePlanner planner = new(repository, new GridGenerator(),
            new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        RouteAlternative route = Assert.Single(await planner.PlanAsync(points,
            new RoutingOptions(CellSizeMetres: cellSize), default));
        Assert.True(route.IsConceptual);
        int previous = -1;
        foreach (GeoCoordinate point in points)
        {
            int index = route.Geometry.ToList().FindIndex(previous + 1, vertex => vertex.DistanceTo(point) < 0.01);
            Assert.True(index > previous);
            previous = index;
        }
        Assert.Equal(5, route.Metrics.ProposedOverheadCrossings);
        route.ValidateConceptualCrossings();
        LineString geometry = new(route.Geometry.Select(point => new Coordinate(point.Longitude, point.Latitude)).ToArray());
        NetTopologySuite.IO.WKBReader reader = new();
        Assert.All((await repository.QueryAsync(repository.Info.Bounds, default)).Where(feature => feature.Kind == TerrainKind.Building),
            building => Assert.False(reader.Read(building.Wkb).Intersects(geometry)));
        using TemporaryDirectory folder = new();
        JsonSavedRouteStore store = new(Path.Combine(folder.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), "Screenshot with ground detour", DateTimeOffset.UtcNow,
            points.Select(point => new Waypoint(Guid.NewGuid(), point)).ToArray(), [route], route.Id,
            new RoutingOptions(CellSizeMetres: cellSize));
        store.Add(saved);
        RouteAlternative restored = Assert.Single(store.Read(saved.Id).Alternatives);
        Assert.Equal(route.Geometry, restored.Geometry);
        Assert.Equal(5, restored.ConceptualCrossings!.Count);
        restored.ValidateConceptualCrossings();
    }

    [Fact]
    public async Task ScreenshotFiveWaypointsBuildAnOverheadRouteOnBundledMinsk()
    {
        GeoCoordinate[] points =
        [
            new(53.944718, 27.502745), new(53.945378, 27.502633), new(53.945518, 27.503609),
            new(53.946482, 27.504787), new(53.946230, 27.502199)
        ];
        GridRoutePlanner planner = new(new SqliteGeodataRepository(TestData.RealData), new GridGenerator(),
            new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        RouteAlternative route = Assert.Single(await planner.PlanAsync(points, new RoutingOptions(), default));
        Assert.True(route.IsConceptual);
        int previous = -1;
        foreach (GeoCoordinate point in points)
        {
            int index = route.Geometry.ToList().FindIndex(previous + 1, vertex => vertex.DistanceTo(point) < 0.01);
            Assert.True(index > previous);
            previous = index;
        }
        Assert.True(route.Metrics.ProposedOverheadCrossings > 0);
        route.ValidateConceptualCrossings();
    }

    [Fact]
    public async Task MultipleWaypointsRetainSeparateOverheadContactsAndSurviveReload()
    {
        GeoCoordinate[] points = [TestData.P(140, 140), TestData.P(240, 160), TestData.P(300, 220)];
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 200), Road(2, 260))
            .PlanAsync(points, TestData.Options, default));
        Assert.Equal(points, route.Geometry);
        Assert.Equal(2, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(new long[] { 1, 2 }, route.ConceptualCrossings!.Select(crossing => crossing.Witness.RoadId));
        ConceptualRoadCrossing falseContact = route.ConceptualCrossings![0] with { Location = TestData.P(200, 170) };
        Assert.False(ConceptualCrossingPolicy.MatchesSavedGeometry(falseContact, route.Geometry));
        using TemporaryDirectory folder = new();
        JsonSavedRouteStore store = new(Path.Combine(folder.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), "Waypoint crossings", DateTimeOffset.UtcNow,
            points.Select(point => new Waypoint(Guid.NewGuid(), point)).ToArray(), [route], route.Id, TestData.Options);
        store.Add(saved);
        RouteAlternative restored = Assert.Single(store.Read(saved.Id).Alternatives);
        Assert.Equal(points, restored.Geometry);
        Assert.Equal(2, restored.ConceptualCrossings!.Count);
        restored.ValidateConceptualCrossings();
    }

    [Theory]
    [InlineData(TerrainKind.Building)]
    [InlineData(TerrainKind.Lake)]
    public async Task MultipleWaypointOverheadRoutePreservesIndependentBarriers(TerrainKind kind)
    {
        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() =>
            ConceptualCrossingTests.Planner(Road(1, 200), TestData.Polygon(2, kind, 250, 0, 270, 700))
                .PlanAsync([TestData.P(140, 140), TestData.P(240, 160), TestData.P(300, 220)], TestData.Options, default));
        Assert.Contains(error.Reason, new[] { PlanningErrorReason.NoRouteInSearchArea, PlanningErrorReason.GridConnectionUnavailable });
    }

    [Fact]
    public async Task MultipleWaypointOverheadRouteCannotExceedCombinedLengthLimit()
    {
        await Assert.ThrowsAsync<PlanningException>(() => ConceptualCrossingTests.Planner(Road(1, 200), Road(2, 260))
            .PlanAsync([TestData.P(140, 140), TestData.P(240, 160), TestData.P(300, 220)],
                TestData.Options with { MaxRouteLengthMetres = 180 }, default));
    }

    [Theory]
    [InlineData("unknown-surface")]
    [InlineData("oneway-multilane")]
    [InlineData("multipart-oblique")]
    [InlineData("legacy-package")]
    public async Task UnavailableGroundRouteOffersOverheadRegardlessOfRoadTags(string scenario)
    {
        MapFeature road = Road(1, 220);
        if (scenario == "oneway-multilane")
        {
            road = road with
            {
                RoadAttributes = road.RoadAttributes! with
                {
                    Direction = RoadDirection.Forward,
                    TotalLanes = 4,
                    SourceTags = "{\"highway\":\"primary\",\"oneway\":\"yes\",\"lanes\":\"4\"}"
                }
            };
        }
        if (scenario == "multipart-oblique")
        {
            GeoCoordinate start = TestData.P(220, 0);
            GeoCoordinate junction = TestData.P(220, 700);
            GeoCoordinate end = TestData.P(300, 700);
            LineString axis = new([new(start.Longitude, start.Latitude), new(junction.Longitude, junction.Latitude)]);
            LineString branch = new([new(junction.Longitude, junction.Latitude), new(end.Longitude, end.Latitude)]);
            road = road with { Wkb = new MultiLineString([axis, branch]).AsBinary() };
        }
        if (scenario == "legacy-package")
        {
            road = road with { RoadAttributes = null };
        }
        GeoCoordinate[] points = [TestData.P(140, 140), TestData.P(300, 220)];
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(road)
            .PlanAsync(points, TestData.Options, default));
        Assert.True(route.IsConceptual);
        Assert.Equal(points[0], route.Geometry[0]);
        Assert.Equal(points[1], route.Geometry[^1]);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
        ConceptualRoadCrossing crossing = Assert.Single(route.ConceptualCrossings!);
        Assert.Equal("RoadAfterConventionalSearch", crossing.Witness.Reason.ToString());
        Assert.Equal(road.Id, crossing.Witness.RoadId);
        if (road.RoadAttributes is { } attributes)
        {
            Assert.Equal(attributes, crossing.Witness.Attributes);
        }
        using TemporaryDirectory directory = new();
        JsonSavedRouteStore store = new(Path.Combine(directory.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), scenario, DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), points[0]), new(Guid.NewGuid(), points[1])], [route], route.Id, TestData.Options);
        store.Add(saved);
        RouteAlternative restored = Assert.Single(store.Read(saved.Id).Alternatives);
        Assert.True(restored.IsConceptual);
        Assert.Equal(route.Metrics, restored.Metrics);
        Assert.Equal(crossing.Location, Assert.Single(restored.ConceptualCrossings!).Location);
    }

    [Fact]
    public async Task SeveralBlockedRoadsRetainEveryOverheadContactAfterReload()
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 200), Road(2, 260))
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        Assert.True(route.IsConceptual);
        Assert.Equal(2, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(new long[] { 1, 2 }, route.ConceptualCrossings!.Select(crossing => crossing.Witness.RoadId));
        route.ValidateConceptualCrossings();
        ConceptualRoadCrossing first = route.ConceptualCrossings![0];
        RouteAlternative duplicate = route with { ConceptualCrossings = [first, first] };
        Assert.Throws<ArgumentException>(duplicate.ValidateConceptualCrossings);
        using TemporaryDirectory directory = new();
        JsonSavedRouteStore store = new(Path.Combine(directory.DirectoryPath, "routes.json"));
        SavedRoute saved = new(Guid.NewGuid(), "Two roads", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), route.Geometry[0]), new(Guid.NewGuid(), route.Geometry[^1])], [route], route.Id, TestData.Options);
        store.Add(saved);
        Assert.Equal(2, Assert.Single(store.Read(saved.Id).Alternatives).ConceptualCrossings!.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsableConventionalBridgeAlwaysPreventsOverheadFallback(bool intermediatePoint)
    {
        GeoCoordinate[] points = intermediatePoint
            ? [TestData.P(140, 140), TestData.P(180, 160), TestData.P(300, 140)]
            : [TestData.P(140, 140), TestData.P(300, 140)];
        IReadOnlyList<RouteAlternative> routes = await ConceptualCrossingTests.Planner(Road(1, 220),
            TestData.Line(3, TerrainKind.BridgeCandidate, (200, 200), (240, 200)))
            .PlanAsync(points, TestData.Options, default);
        Assert.NotEmpty(routes);
        Assert.All(routes, route => Assert.False(route.IsConceptual));
    }

    [Fact]
    public async Task GroundDetourExceedingLengthLimitStillAllowsShorterOverhead()
    {
        RoutingOptions options = TestData.Options with { MaxRouteLengthMetres = 180 };
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 220),
            TestData.Line(3, TerrainKind.BridgeCandidate, (200, 200), (240, 200)))
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], options, default));
        Assert.True(route.IsConceptual);
        Assert.InRange(route.Metrics.LengthMetres, 159, options.MaxRouteLengthMetres);
    }

    [Fact]
    public async Task ConventionalBridgeContactCanPrecedeAnOverheadContactOnAnotherRoad()
    {
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 200), Road(2, 260),
            TestData.Line(3, TerrainKind.BridgeCandidate, (198, 141), (202, 141)))
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        Assert.True(route.IsConceptual);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(1, route.Metrics.PotentialBridgeCrossings);
        Assert.Equal(2, Assert.Single(route.ConceptualCrossings!).Witness.RoadId);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task UnderpassPreferenceIsPreservedWhenAnotherRoadRequiresOverhead(bool enabled, int expectedOverhead)
    {
        MapFeature underpass = TestData.Line(3, TerrainKind.PedestrianUnderpassCandidate, (180, 140), (220, 140)) with
        { UnderpassRoadIds = [1] };
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 200), Road(2, 260), underpass)
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)],
                TestData.Options with { AllowExperimentalPedestrianUnderpasses = enabled }, default));
        Assert.Equal(expectedOverhead, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(enabled ? new long[] { 3 } : [], route.UnderpassCandidateIds);
        route.ValidateConceptualCrossings();
    }

    [Fact]
    public async Task LaterSearchFailurePreservesAnEarlierLengthDiagnostic()
    {
        GridRoutePlanner planner = new(ConceptualCrossingTests.Repository(Road(1, 220),
            TestData.Polygon(2, TerrainKind.Lake, 250, 130, 270, 150)), new GridGenerator(),
            new LengthThenNoRoutePathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options with { MaxRouteLengthMetres = 180 }, default));
        Assert.Equal(PlanningErrorReason.RouteLengthLimitExceeded, error.Reason);
        Assert.Equal(200, error.ActualRouteLengthMetres);
        Assert.Equal(180, error.MaximumRouteLengthMetres);
    }

    [Fact]
    public async Task NearbySeparateContactsOfOneMultipartRoadAreBothRetained()
    {
        GeoCoordinate first = TestData.P(200, 0);
        GeoCoordinate second = TestData.P(200.0005, 0);
        GeoCoordinate end = TestData.P(200, 700);
        LineString left = new([new(first.Longitude, first.Latitude), new(first.Longitude, end.Latitude)]);
        LineString right = new([new(second.Longitude, second.Latitude), new(second.Longitude, end.Latitude)]);
        MapFeature road = Road(1, 200) with { Wkb = new MultiLineString([left, right]).AsBinary() };
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(road)
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        Assert.Equal(2, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(2, route.ConceptualCrossings!.Count);
        Assert.Equal(2, route.RoadCrossingEvents!.Count);
        route.ValidateConceptualCrossings();
    }

    [Fact]
    public void SavedOverheadContactMustCrossInsideBothSegments()
    {
        GeoCoordinate contact = TestData.P(220, 140);
        GeoCoordinate justBeyond = new(contact.Latitude + 1e-12, contact.Longitude);
        ConceptualRoadCrossing crossing = new(new(1, "way/1", [justBeyond, TestData.P(220, 700)],
            EnclosureReason.RoadAfterConventionalSearch, Road(1, 220).RoadAttributes!), contact);
        Assert.False(ConceptualCrossingPolicy.MatchesSavedGeometry(crossing,
            [TestData.P(140, 140), TestData.P(300, 140)]));
    }

    [Theory]
    [InlineData(TerrainKind.Building)]
    [InlineData(TerrainKind.Lake)]
    public async Task OverheadRoadPermissionPreservesIndependentObstacles(TerrainKind kind)
    {
        MapFeature obstacle = TestData.Polygon(2, kind, 250, 130, 270, 150);
        RouteAlternative route = Assert.Single(await ConceptualCrossingTests.Planner(Road(1, 220), obstacle).PlanAsync(
            [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
        LineString geometry = new(route.Geometry.Select(point => new Coordinate(point.Longitude, point.Latitude)).ToArray());
        Assert.False(new NetTopologySuite.IO.WKBReader().Read(obstacle.Wkb).Intersects(geometry));
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        route.ValidateConceptualCrossings();
    }

    private static MapFeature Road(long id, double x) => TestData.Line(id, TerrainKind.Road, (x, 0), (x, 700)) with
    {
        RoadAttributes = new($"way/{id}", RoadSurface.Unknown, null, RoadDirection.Unknown,
            null, null, null, null, [], "{\"highway\":\"service\"}")
    };

    private sealed class LengthThenNoRoutePathfinder : IGridPathfinder
    {
        private bool _reportedLength;

        public IReadOnlyList<int>? FindPath(IRoutingGraph graph, CancellationToken cancellationToken)
        {
            if (!_reportedLength)
            {
                _reportedLength = true;
                throw new PlanningException("Synthetic over-limit route.", PlanningErrorReason.RouteLengthLimitExceeded)
                { ActualRouteLengthMetres = 200, MaximumRouteLengthMetres = 180 };
            }
            return null;
        }
    }
}
