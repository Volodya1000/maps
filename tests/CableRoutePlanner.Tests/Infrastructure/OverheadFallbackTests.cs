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

    [Fact]
    public async Task UsableConventionalBridgeAlwaysPreventsOverheadFallback()
    {
        IReadOnlyList<RouteAlternative> routes = await ConceptualCrossingTests.Planner(Road(1, 220),
            TestData.Line(3, TerrainKind.BridgeCandidate, (200, 200), (240, 200)))
            .PlanAsync([TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default);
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
        await Assert.ThrowsAsync<PlanningException>(() => ConceptualCrossingTests.Planner(Road(1, 220),
            TestData.Polygon(2, kind, 250, 130, 270, 150)).PlanAsync(
                [TestData.P(140, 140), TestData.P(300, 140)], TestData.Options, default));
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
