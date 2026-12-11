using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RoadAttributeTests
{
    [Theory]
    [InlineData(RoadSurface.Dirt, 90, true, true)]
    [InlineData(RoadSurface.Sand, 75, true, true)]
    [InlineData(RoadSurface.Sand, 74.999, true, false)]
    [InlineData(RoadSurface.Asphalt, 90, true, false)]
    [InlineData(RoadSurface.Unknown, 90, true, false)]
    [InlineData(RoadSurface.Other, 90, true, false)]
    [InlineData(RoadSurface.Conflict, 90, true, false)]
    [InlineData(RoadSurface.Dirt, 90, false, false)]
    public void DirectSurfacePermissionRequiresVerifiedSurfaceAndTransversePassage(
        RoadSurface surface, double angle, bool crosses, bool expected) =>
        Assert.Equal(expected, TerrainTraversalPolicy.AllowsDirectRoadCrossing(surface, angle, crosses));

    [Fact]
    public void TotalOnlyAndExplicitReverseDirectionRemainSeparateEvidence()
    {
        RoadAttributes road = new("way/12", RoadSurface.Dirt, "earth", RoadDirection.Backward,
            2, null, null, null, [], "{\"oneway\":\"-1\"}");

        Assert.Null(road.ForwardLanes);
        Assert.Null(road.BackwardLanes);
        Assert.Null(road.CentreLanes);
        Assert.Equal(2, road.TotalLanes);
        Assert.Equal(RoadDirection.Backward, road.Direction);
    }

    [Theory]
    [InlineData(RoadCrossingKind.DirectDirt)]
    [InlineData(RoadCrossingKind.DirectSand)]
    public void GroundSurfacePassagePreservesApplicableGroundElevation(RoadCrossingKind kind)
    {
        GeoCoordinate start = TestData.P(50, 0);
        GeoCoordinate end = TestData.P(150, 0);
        double length = start.DistanceTo(end);
        RouteAlternative route = new(Guid.NewGuid(), "Грунт", [start, end],
            new(length, 0, 0, 1, 0, 0, length, null),
            RoadCrossingEvents: [new(1, kind, TestData.P(100, 0))]);
        RouteAlternative elevated = route.WithElevationSamples(new("test", "1", "test", 10, "test", new Uri("https://example.com")),
            [new(start, 0, 100, null), new(end, length, 110, 10)], length);

        Assert.True(elevated.ElevationProfile!.IsCableLengthApplicable);
        Assert.True(elevated.Metrics.SurfaceLengthMetres > length);
    }
}
