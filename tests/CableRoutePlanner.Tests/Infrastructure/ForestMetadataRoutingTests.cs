using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ForestMetadataRoutingTests
{
    [Theory]
    [InlineData(ForestLeafType.Broadleaved)]
    [InlineData(ForestLeafType.Needleleaved)]
    [InlineData(ForestLeafType.Mixed)]
    [InlineData(ForestLeafType.Unknown)]
    public async Task LeafTypeDoesNotChangeRouteGeometryMetricsOrCost(ForestLeafType leafType)
    {
        MapFeature plain = TestData.Polygon(1, TerrainKind.Forest, 0, 0, 400, 400);
        MapFeature typed = plain with { ForestAttributes = new(leafType, "way/1") };
        GeoCoordinate[] points = [TestData.P(20, 200), TestData.P(380, 200)];
        IReadOnlyList<RouteAlternative> expected = await TestData.Planner(plain).PlanAsync(points, TestData.Options, default);
        IReadOnlyList<RouteAlternative> actual = await TestData.Planner(typed).PlanAsync(points, TestData.Options, default);
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Count, actual.Count);
        for (int index = 0; index < expected.Count; index++)
        {
            Assert.Equal(expected[index].Geometry, actual[index].Geometry);
            Assert.Equal(expected[index].Metrics, actual[index].Metrics);
        }
    }
}
