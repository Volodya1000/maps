using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class MetroStationRepositoryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LegacyPackagesDisplaySourcedStationsWithinPackageAndQueryBounds(int schemaVersion)
    {
        GeoBounds minsk = new(27.4, 53.8, 27.75, 54.0);
        using SqliteGeodataFixture fixture = new([], null, bounds: minsk, schemaVersion: schemaVersion);
        IReadOnlyList<MetroStation> stations = await fixture.Repository.QueryMetroStationsAsync(minsk, default);
        Assert.NotEmpty(stations);
        MetroStation victory = Assert.Single(stations, station => station.Name == "Площадь Победы");
        Assert.Equal(12532814176, victory.OsmId);
        Assert.All(stations, station => Assert.True(minsk.Contains(station.Coordinate)));
        Assert.Empty(await fixture.Repository.QueryMetroStationsAsync(new GeoBounds(30, 52, 31, 53), default));
        Assert.Empty(await fixture.Repository.QueryAsync(minsk, default));
        using SqliteGeodataFixture outside = new([], null, bounds: new GeoBounds(30, 52, 31, 53), schemaVersion: schemaVersion);
        Assert.Empty(await outside.Repository.QueryMetroStationsAsync(minsk, default));
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Repository.QueryMetroStationsAsync(minsk, cancelled.Token));
    }
}
