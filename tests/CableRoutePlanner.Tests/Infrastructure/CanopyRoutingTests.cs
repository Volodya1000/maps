using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class CanopyRoutingTests
{
    [Fact]
    public async Task DenseForestFollowsTheCurvedBoundaryWithoutCuttingIt()
    {
        GeoCoordinate centre = TestData.P(250, 250);
        Polygon forest = (Polygon)new Point(centre.Longitude, centre.Latitude).Buffer(0.0008, 12);
        MapFeature feature = new(1, TerrainKind.DenseForest, new WKBWriter().Write(forest), "");
        GeoCoordinate[] ends = [TestData.P(70, 230), TestData.P(365, 245)];
        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(feature).PlanAsync(ends, TestData.Options, default);
        Assert.NotEmpty(routes);
        foreach (RouteAlternative route in routes)
        {
            LineString path = new(route.Geometry.Select(p => new Coordinate(p.Longitude, p.Latitude)).ToArray());
            Assert.False(forest.Intersects(path));
            Assert.True(path.NumPoints > 5);
            Assert.All(path.Coordinates.Skip(1).SkipLast(1), p =>
                Assert.InRange(forest.Distance(new Point(p)), 0, 0.00005));
        }
    }

    [Fact]
    public async Task OpenCanopyForestIsCrossedDirectlyAndStillCountsAsForest()
    {
        MapFeature forest = TestData.Polygon(1, TerrainKind.OpenCanopyForest, 0, 0, 400, 400);
        GeoCoordinate[] ends = [TestData.P(15, 205), TestData.P(375, 190)];
        IReadOnlyList<RouteAlternative> routes = await TestData.Planner(forest).PlanAsync(ends, TestData.Options, default);
        RouteAlternative route = Assert.Single(routes);
        Assert.Equal(ends, route.Geometry);
        Assert.Equal(route.Metrics.LengthMetres, route.Metrics.ForestMetres, precision: 5);
    }
}
