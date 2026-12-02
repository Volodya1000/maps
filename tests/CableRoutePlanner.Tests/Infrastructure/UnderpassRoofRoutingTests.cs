using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure;
using CableRoutePlanner.Infrastructure.Geography;
using CableRoutePlanner.Infrastructure.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class UnderpassRoofRoutingTests
{
    private static readonly MapFeature Road = TestData.Line(1, TerrainKind.Road, (-500, 150), (1000, 150));
    private static readonly MapFeature Steps = TestData.Line(2, TerrainKind.PedestrianUnderpassCandidate, (163, 130), (163, 137), (163, 145)) with
    {
        UnderpassTopology = new(2, [10, 11, 12], [10])
    };
    private static readonly MapFeature Tunnel = TestData.Line(3, TerrainKind.PedestrianUnderpassCandidate, (163, 145), (163, 170)) with
    {
        UnderpassTopology = new(2, [12, 13], [13]),
        UnderpassRoadIds = [1]
    };
    private static readonly MapFeature Roof = TestData.Polygon(4, TerrainKind.Building, 155, 130, 170, 142) with
    {
        UnderpassRoofEntranceNodeIds = [10]
    };
    private static readonly RoutingOptions Options = TestData.Options with { AllowExperimentalPedestrianUnderpasses = true };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedCoveredEntranceConnectsSurfaceWaypointToTunnelAcrossRoad(bool startOnEntrance)
    {
        using SqliteGeodataFixture data = new([Road, Steps, Tunnel, Roof], null, schemaVersion: 3);
        GridRoutePlanner planner = new(data.Repository, new GridGenerator(), new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningSession session = new(planner, new GeodataPointPlacementValidator(data.Repository));
        GeoCoordinate start = TestData.P(163, startOnEntrance ? 130 : 120);
        GeoCoordinate end = TestData.P(163, 180);
        await session.AddAsync(start, default);
        await session.AddAsync(end, default);

        RouteAlternative alternative = Assert.Single(await session.BuildAsync(Options, default));

        Assert.Equal(start, alternative.Geometry[0]);
        Assert.Equal(end, alternative.Geometry[^1]);
        Assert.Contains(TestData.P(163, 137), alternative.Geometry);
        Assert.Contains(TestData.P(163, 145), alternative.Geometry);
        RoadCrossingEvent crossing = Assert.Single(alternative.RoadCrossingEvents!);
        Assert.Equal(RoadCrossingKind.PedestrianUnderpass, crossing.Kind);
        Assert.Single(alternative.UnderpassPassages!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ElevatedRoofAllowsItsMappedUndergroundNetwork(bool roofCoversEntrance)
    {
        MapFeature elevatedRoof = TestData.Polygon(5, TerrainKind.Building, 155, roofCoversEntrance ? 128 : 133, 170, 143) with
        {
            UnderpassElevatedRoofNetworkIds = [2]
        };
        using SqliteGeodataFixture data = new([Road, Steps, Tunnel, elevatedRoof], null, schemaVersion: 3);
        GridRoutePlanner planner = new(data.Repository, new GridGenerator(), new AStarGridPathfinder(), NullLogger<GridRoutePlanner>.Instance);
        PlanningSession session = new(planner, new GeodataPointPlacementValidator(data.Repository));
        GeoCoordinate start = TestData.P(163, 130);
        GeoCoordinate end = TestData.P(163, 170);
        await session.AddAsync(start, default);
        await session.AddAsync(end, default);

        RouteAlternative alternative = Assert.Single(await session.BuildAsync(Options, default));

        Assert.Equal(start, alternative.Geometry[0]);
        Assert.Equal(end, alternative.Geometry[^1]);
        Assert.InRange(alternative.Metrics.LengthMetres, 39.9, 40.1);
        Assert.Equal(2, Assert.Single(alternative.UnderpassPassages!).NetworkId);
        Assert.Equal(RoadCrossingKind.PedestrianUnderpass, Assert.Single(alternative.RoadCrossingEvents!).Kind);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(6, true)]
    public async Task ElevatedRoofStillRequiresTheAssociatedConfirmedEntrance(long roofNetwork, bool surfaceEntrance)
    {
        MapFeature elevatedRoof = TestData.Polygon(5, TerrainKind.Building, 155, 128, 170, 143) with
        {
            UnderpassElevatedRoofNetworkIds = [roofNetwork]
        };
        MapFeature steps = Steps with { UnderpassTopology = new(2, [10, 11, 12], surfaceEntrance ? [10] : []) };
        GeodataPointPlacementValidator validator = new(new MemoryData(steps, elevatedRoof));

        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() =>
            validator.ValidateAsync(TestData.P(163, 130), default));

        Assert.Equal(PlanningErrorReason.BlockedTerrain, error.Reason);
        Assert.Equal(TerrainKind.Building, error.TerrainKind);
    }

    [Fact]
    public void SurfaceSegmentsCannotCrossAnElevatedRoofEvenFromItsEntrance()
    {
        LocalProjection projection = new(TestData.P(0, 0));
        MapFeature elevatedRoof = TestData.Polygon(5, TerrainKind.Building, 155, 128, 170, 143) with
        {
            UnderpassElevatedRoofNetworkIds = [2]
        };
        TerrainEvaluator evaluator = new([Steps, elevatedRoof], projection, allowUnderpasses: true);
        Coordinate portal = projection.Forward(TestData.P(163, 130));
        Coordinate outside = projection.Forward(TestData.P(163, 124));
        Coordinate underground = projection.Forward(TestData.P(163, 137));

        Assert.NotNull(evaluator.Evaluate(portal, underground));
        Assert.Null(evaluator.EvaluateForSearch(portal, underground));
        Assert.Null(evaluator.EvaluateForSearch(outside, portal));
        Assert.Null(evaluator.Evaluate(outside, portal));
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public async Task ExactEntranceStillRejectsAnUnverifiedBuilding(long linkedNode, bool onlyRoof)
    {
        MapFeature canopy = Roof with { UnderpassRoofEntranceNodeIds = [linkedNode] };
        MapFeature building = Roof with { Id = 5, UnderpassRoofEntranceNodeIds = null };
        MapFeature[] features = onlyRoof ? [Steps, canopy] : [Steps, canopy, building];
        GeodataPointPlacementValidator validator = new(new MemoryData(features));

        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() =>
            validator.ValidateAsync(TestData.P(163, 130), default));

        Assert.Equal(PlanningErrorReason.BlockedTerrain, error.Reason);
        Assert.Equal(TerrainKind.Building, error.TerrainKind);
    }

    [Fact]
    public async Task WaypointInsideRoofAwayFromEntranceIsBlocked()
    {
        GeodataPointPlacementValidator validator = new(new MemoryData(Steps, Roof));

        PlanningException error = await Assert.ThrowsAsync<PlanningException>(() =>
            validator.ValidateAsync(TestData.P(163, 137), default));

        Assert.Equal(PlanningErrorReason.BlockedTerrain, error.Reason);
        Assert.Equal(TerrainKind.Building, error.TerrainKind);
    }

    [Fact]
    public void RoofOnlyPermitsExactTunnelEdgesAndEntranceTouches()
    {
        LocalProjection projection = new(TestData.P(0, 0));
        MapFeature unrelatedTunnel = TestData.Line(6, TerrainKind.PedestrianUnderpassCandidate, (156, 134), (169, 134)) with
        {
            UnderpassTopology = new(6, [15, 16], [15, 16])
        };
        TerrainEvaluator evaluator = new([Road, Steps, Tunnel, Roof, unrelatedTunnel], projection, allowUnderpasses: true);
        Coordinate origin = projection.Forward(TestData.P(163, 130));
        Coordinate underground = projection.Forward(TestData.P(163, 137));
        Coordinate offTunnel = projection.Forward(TestData.P(164, 137));
        Coordinate outside = projection.Forward(TestData.P(164, 125));

        Assert.NotNull(evaluator.Evaluate(outside, origin));
        Assert.NotNull(evaluator.Evaluate(origin, underground));
        Assert.Null(evaluator.EvaluateForSearch(origin, underground));
        Assert.Null(evaluator.Evaluate(origin, offTunnel));
        Assert.Null(evaluator.Evaluate(
            projection.Forward(TestData.P(156, 134)), projection.Forward(TestData.P(169, 134))));
        Assert.Null(new TerrainEvaluator([Steps, Roof], projection).Evaluate(origin, underground));
    }

    [Fact]
    public void CoincidentUndergroundEdgesRequireRoofAccessForEveryPossibleNetwork()
    {
        LocalProjection projection = new(TestData.P(0, 0));
        MapFeature lowerSteps = TestData.Line(6, TerrainKind.PedestrianUnderpassCandidate, (163, 137), (163, 130)) with
        {
            UnderpassTopology = new(6, [21, 20], [20])
        };
        Coordinate portal = projection.Forward(TestData.P(163, 130));
        Coordinate shared = projection.Forward(TestData.P(163, 137));
        Coordinate upperOnly = projection.Forward(TestData.P(163, 145));
        TerrainEvaluator oneNetwork = new([Steps, Roof, lowerSteps], projection, allowUnderpasses: true);

        Assert.Null(oneNetwork.EvaluateForSearch(portal, shared, traversingUnderpassPortal: true));
        Assert.Null(oneNetwork.Evaluate(shared, portal));
        Assert.NotNull(oneNetwork.Evaluate(shared, upperOnly));

        MapFeature bothRoofs = Roof with { UnderpassRoofEntranceNodeIds = [10, 20] };
        TerrainEvaluator bothNetworks = new([Steps, bothRoofs, lowerSteps], projection, allowUnderpasses: true);
        Assert.NotNull(bothNetworks.EvaluateForSearch(portal, shared, traversingUnderpassPortal: true));
        Assert.NotNull(bothNetworks.Evaluate(shared, portal));
    }

    [Fact]
    public void OrdinaryBuildingStillBlocksAnOtherwisePermittedUndergroundSegment()
    {
        LocalProjection projection = new(TestData.P(0, 0));
        MapFeature building = TestData.Polygon(6, TerrainKind.Building, 162, 134, 164, 135);
        TerrainEvaluator evaluator = new([Road, Steps, Tunnel, Roof, building], projection, allowUnderpasses: true);

        Assert.Null(evaluator.Evaluate(projection.Forward(TestData.P(163, 130)), projection.Forward(TestData.P(163, 137))));
    }
}
