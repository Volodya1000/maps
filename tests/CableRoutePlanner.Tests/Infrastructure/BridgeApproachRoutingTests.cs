using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class BridgeApproachRoutingTests
{
    [Fact]
    public async Task SupportedBridgeApproachesReachBothBanksAndRemainUnapproved()
    {
        MapFeature river = TestData.Polygon(1, TerrainKind.River, 140, -10_000, 160, 10_000);
        MapFeature bridge = TestData.Line(2, TerrainKind.BridgeCandidate, (147, 150), (153, 150));
        MapFeature recovered = bridge with
        {
            WaterCrossingWkb = TestData.Line(2, TerrainKind.BridgeCandidate,
                (137, 147), (147, 150), (153, 150), (163, 147)).Wkb
        };
        GeoCoordinate[] endpoints = [TestData.P(125, 149), TestData.P(175, 150)];

        PlanningException missing = await Assert.ThrowsAsync<PlanningException>(
            () => TestData.Planner(river, bridge).PlanAsync(endpoints, TestData.Options, default));
        Assert.Equal(PlanningErrorReason.NoRouteInSearchArea, missing.Reason);

        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(river, recovered)
            .PlanAsync(endpoints, TestData.Options, default);
        Assert.NotEmpty(routes);
        Assert.All(routes, route =>
        {
            Assert.Equal(1, route.Metrics.PotentialBridgeCrossings);
            Assert.Equal(0, route.Metrics.ApprovedWaterCrossings);
            Assert.Equal(endpoints[0], route.Geometry[0]);
            Assert.Equal(endpoints[1], route.Geometry[^1]);
        });
    }

    [Theory]
    [InlineData(TerrainKind.Lake)]
    [InlineData(TerrainKind.Road)]
    public async Task BridgeApproachesRequireSeparateRoadPermissionAndCannotOpenALake(TerrainKind kind)
    {
        MapFeature river = TestData.Polygon(1, TerrainKind.River, 140, -10_000, 160, 10_000);
        MapFeature bridge = TestData.Line(2, TerrainKind.BridgeCandidate, (147, 150), (153, 150)) with
        {
            WaterCrossingWkb = TestData.Line(2, TerrainKind.BridgeCandidate,
                (137, 147), (147, 150), (153, 150), (163, 147)).Wkb
        };
        MapFeature barrier = kind == TerrainKind.Road
            ? TestData.Line(3, kind, (136, -10_000), (136, 10_000))
            : TestData.Polygon(3, kind, 135, -10_000, 137, 10_000);
        GeoCoordinate[] endpoints = [TestData.P(125, 149), TestData.P(175, 150)];

        if (kind == TerrainKind.Road)
        {
            RouteAlternative route = Assert.Single(await TestData.Planner(river, bridge, barrier)
                .PlanAsync(endpoints, TestData.Options, default));
            Assert.True(route.IsConceptual);
            Assert.Equal(1, route.Metrics.ProposedOverheadCrossings);
            Assert.Equal(3, Assert.Single(route.ConceptualCrossings!).Witness.RoadId);
            Assert.Equal(1, route.Metrics.PotentialBridgeCrossings);
        }
        else
        {
            PlanningException error = await Assert.ThrowsAsync<PlanningException>(
                () => TestData.Planner(river, bridge, barrier).PlanAsync(endpoints, TestData.Options, default));
            Assert.Equal(PlanningErrorReason.NoRouteInSearchArea, error.Reason);
        }
    }
}
