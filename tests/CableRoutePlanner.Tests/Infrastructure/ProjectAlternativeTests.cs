using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ProjectAlternativeTests
{
    private static GeoCoordinate[] Endpoints => [TestData.P(30, 250), TestData.P(360, 250)];
    private static MapFeature Barrier => TestData.Line(1, TerrainKind.Road, (85, 0), (85, 700)) with
    {
        RoadAttributes = new("way/1", RoadSurface.Unknown, null, RoadDirection.Unknown,
            null, null, null, null, [], "{\"highway\":\"service\"}")
    };

    [Fact]
    public async Task ForestOptionPreservesDirectProposalAndAddsClearCorridor()
    {
        MapFeature forest = TestData.Polygon(2, TerrainKind.Forest, 125, 210, 225, 290);
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, forest);
        RouteAlternative original = Assert.Single(await planner.PlanAsync(Endpoints, TestData.Options, default));
        Assert.InRange(original.Metrics.ForestMetres, 99, 101);

        RoutingOptions options = TestData.Options with { ExploreForestDetours = true };
        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(Endpoints, options, default);

        Assert.Equal(2, routes.Count);
        Assert.Equal(original.Geometry, routes[0].Geometry);
        Assert.Equal(original.Metrics, routes[0].Metrics);
        RouteAlternative detour = routes[1];
        Assert.Equal(0, detour.Metrics.ForestMetres);
        Assert.InRange(detour.Metrics.LengthMetres, 331, 445.5);
        AssertProposal(detour);
        Assert.False(Line(detour).Crosses(new WKBReader().Read(forest.Wkb)));
    }

    [Fact]
    public async Task BuiltUpOptionAvoidsClusterWithoutAddingCrossings()
    {
        MapFeature[] buildings = Enumerable.Range(0, 8)
            .Select(i => TestData.Polygon(i + 2, TerrainKind.Building, 115 + 20 * i, 264, 125 + 20 * i, 274)).ToArray();
        IRoutePlanner planner = ConceptualCrossingTests.Planner([Barrier, .. buildings]);

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(Endpoints,
            TestData.Options with { ExploreBuiltUpDetours = true }, default);

        Assert.Equal(2, routes.Count);
        Assert.Equal(2, routes[0].Geometry.Count);
        AssertProposal(routes[1]);
        Assert.InRange(routes[1].Metrics.LengthMetres, 331, 445.5);
        Assert.Contains(routes[1].Geometry, point => point.Latitude < TestData.P(0, 220).Latitude);
        Assert.All(buildings, building => Assert.False(Line(routes[1]).Intersects(new WKBReader().Read(building.Wkb))));
    }

    [Fact]
    public async Task CrossingOptionGoesAroundSpurButKeepsUnavoidableWitness()
    {
        MapFeature spur = TestData.Line(2, TerrainKind.Road, (210, 190), (210, 305));
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, spur);

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(Endpoints,
            TestData.Options with { ExploreCrossingDetours = true }, default);

        Assert.Equal(2, routes.Count);
        Assert.Equal(2, routes[0].Metrics.ProposedOverheadCrossings);
        AssertProposal(routes[1]);
        Assert.False(Line(routes[1]).Intersects(new WKBReader().Read(spur.Wkb)));
    }

    [Fact]
    public async Task LengthLimitRetainsOnlyTheShortProposal()
    {
        MapFeature forest = TestData.Polygon(2, TerrainKind.Forest, 125, 210, 225, 290);
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, forest);

        RouteAlternative route = Assert.Single(await planner.PlanAsync(Endpoints, TestData.Options with
        {
            ExploreForestDetours = true,
            MaxRouteLengthMetres = 332
        }, default));

        Assert.InRange(route.Metrics.ForestMetres, 99, 101);
        AssertProposal(route);
    }

    [Fact]
    public async Task LongForestBypassDoesNotExceedRelativeBudget()
    {
        MapFeature forest = TestData.Polygon(2, TerrainKind.Forest, 110, 80, 245, 420);
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, forest);

        RouteAlternative result = Assert.Single(await planner.PlanAsync(Endpoints,
            TestData.Options with { ExploreForestDetours = true }, default));

        Assert.InRange(result.Metrics.LengthMetres, 329, 331);
        Assert.InRange(result.Metrics.ForestMetres, 134, 136);
    }

    [Fact]
    public async Task NoProposalCanBypassContinuousBuildingWall()
    {
        MapFeature wall = TestData.Polygon(2, TerrainKind.Building, 120, 0, 200, 700);
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, wall);

        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            Endpoints, TestData.Options with { ExploreBuiltUpDetours = true, ExploreForestDetours = true }, default));

        Assert.Equal(PlanningErrorReason.NoRouteInSearchArea, error.Reason);
    }

    [Fact]
    public async Task OrdinaryRouteKeepsPriorityWithAllOptions()
    {
        IRoutePlanner planner = ConceptualCrossingTests.Planner();
        RouteAlternative result = Assert.Single(await planner.PlanAsync(Endpoints,
            TestData.Options with { ExploreForestDetours = true, ExploreBuiltUpDetours = true, ExploreCrossingDetours = true }, default));

        Assert.False(result.IsConceptual);
        Assert.Equal(0, result.Metrics.RoadCrossings);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 60)]
    [InlineData(4, 70)]
    public async Task CountsOverlappingBuildingIntervalsOnce(int count, double expected)
    {
        // At a 30 m offset each 50 m radius contributes a chord of 80 m.
        // Three centres 10 m apart overlap for 60 m. A fourth extends that by 10 m.
        MapFeature[] buildings = Enumerable.Range(0, count).Select(i =>
            TestData.Polygon(2 + i, TerrainKind.Building, 158 + i * 10, 278, 162 + i * 10, 282)).ToArray();
        IRoutePlanner planner = ConceptualCrossingTests.Planner([Barrier, .. buildings]);

        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(Endpoints,
            TestData.Options with { ExploreBuiltUpDetours = true }, default);

        ProjectComparison baseline = Assert.IsType<ProjectComparison>(routes[0].ProjectComparison);
        Assert.Equal(ProjectGoal.Baseline, baseline.Goal);
        Assert.InRange(baseline.BuiltUpMetres, expected - 0.1, expected + 0.1);
        Assert.Equal(count < 3 ? 1 : 2, routes.Count);
    }

    [Fact]
    public async Task SavedChoiceKeepsItsGoalAndSettingsAndRemainsAProposal()
    {
        using TemporaryDirectory folder = new();
        string path = Path.Combine(folder.DirectoryPath, "routes.json");
        MapFeature spur = TestData.Line(2, TerrainKind.Road, (210, 190), (210, 305));
        IRoutePlanner planner = ConceptualCrossingTests.Planner(Barrier, spur);
        RoutingOptions options = TestData.Options with { ExploreCrossingDetours = true };
        IReadOnlyList<RouteAlternative> routes = await planner.PlanAsync(Endpoints, options, default);
        SavedRoute saved = new(Guid.NewGuid(), "Две дороги", DateTimeOffset.UtcNow,
            [new(Guid.NewGuid(), Endpoints[0]), new(Guid.NewGuid(), Endpoints[1])], routes, routes[1].Id, options);

        new JsonSavedRouteStore(path).Add(saved);
        SavedRoute restored = new JsonSavedRouteStore(path).Read(saved.Id);

        Assert.Equal(options, restored.Options);
        Assert.Equal(routes[1].Id, restored.SelectedAlternativeId);
        Assert.Equal(new ProjectComparison(ProjectGoal.FewerCrossings, 0), restored.Alternatives[1].ProjectComparison);
        AssertProposal(restored.Alternatives[1]);
    }

    private static LineString Line(RouteAlternative route) =>
        new(route.Geometry.Select(p => new Coordinate(p.Longitude, p.Latitude)).ToArray());

    private static void AssertProposal(RouteAlternative route)
    {
        Assert.True(route.IsConceptual);
        Assert.Equal(1, route.Metrics.RoadCrossings);
        Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
        Assert.Equal(1, Assert.Single(route.ConceptualCrossings!).Witness.RoadId);
        Assert.InRange(route.Geometry[0].DistanceTo(Endpoints[0]), 0, 0.01);
        Assert.InRange(route.Geometry[^1].DistanceTo(Endpoints[1]), 0, 0.01);
        route.ValidateConceptualCrossings();
    }
}
