using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MapTrailRepositoryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LegacyPackageWithoutTrailIndexStillShowsClearings(int schemaVersion)
    {
        MapFeature clearing = TestData.Polygon(1, TerrainKind.Clearing, 10, 10, 250, 18);
        using SqliteGeodataFixture fixture = new([clearing], null, schemaVersion: schemaVersion);
        GeoBounds bounds = fixture.Repository.Info.Bounds;
        Assert.Empty(await fixture.Repository.QueryTrailsAsync(bounds, default));
        MapFeature actual = Assert.Single(await fixture.Repository.QueryMapAsync(bounds, 2, default));
        Assert.Equal(TerrainKind.Clearing, actual.Kind);
        Assert.Equal(clearing.Wkb, actual.Wkb);
    }

    [Fact]
    public async Task OnlyIntersectingTrailBoundsAreReadAndRoutingStaysEmpty()
    {
        MapTrail crossing = new(12345678901, new LineString([new(27, 54.002), new(27.006, 54.002)]).AsBinary());
        MapTrail outside = new(8, new LineString([new(27.001, 54.005), new(27.003, 54.005)]).AsBinary());
        using SqliteGeodataFixture fixture = new([], null, trails: [outside, crossing]);
        GeoBounds bounds = new(27.001, 54.001, 27.003, 54.003);
        MapTrail actual = Assert.Single(await fixture.Repository.QueryTrailsAsync(bounds, default));
        Assert.Equal(crossing.OsmWayId, actual.OsmWayId);
        Assert.Equal(crossing.Wkb, actual.Wkb);
        Assert.Empty(await fixture.Repository.QueryAsync(fixture.Repository.Info.Bounds, default));
        Assert.Empty(await fixture.Repository.QueryLandCoverAsync(fixture.Repository.Info.Bounds, default));
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Repository.QueryTrailsAsync(bounds, cancellation.Token));
    }
}
