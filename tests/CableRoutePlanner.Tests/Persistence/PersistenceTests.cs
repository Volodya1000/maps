using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class PersistenceTests
{
    [Theory]
    [InlineData(2, 20)]
    [InlineData(-1, 7)]
    public async Task LegacyPackageReadsOnlyNamedSettlementsWithinViewport(int lod, double resolution)
    {
        MapFeature town = TestData.Polygon(12, TerrainKind.Settlement, 10, 10, 80, 80) with { Name = "Город" };
        MapFeature distant = TestData.Polygon(14, TerrainKind.Settlement, 1200, 1200, 1300, 1300) with { Name = "Далеко" };
        using SqliteGeodataFixture fixture = new([town, distant, town with { Id = 15, Name = " " },
            town with { Id = 16, Kind = TerrainKind.Forest }], lod < 0 ? null : lod);
        MapFeature actual = Assert.Single(await fixture.Repository.QuerySettlementsAsync(fixture.Repository.Info.Bounds, resolution, default));
        Assert.Equal(town.Id, actual.Id);
        Assert.Equal(town.Wkb, actual.Wkb);
    }

    [Fact]
    public async Task OptionalTopologyRoundTripsForRoutingAndDetailMap()
    {
        MapFeature tunnel = TestData.Line(2, TerrainKind.PedestrianUnderpassCandidate, (50, 100), (150, 100)) with
        { UnderpassRoadIds = new long[] { 1 }, UnderpassTopology = new(2, [10, 11], [10, 11]) };
        using SqliteGeodataFixture fixture = new([tunnel], null, schemaVersion: 3);
        foreach (IReadOnlyList<MapFeature> loaded in new[]
        {
            await fixture.Repository.QueryAsync(fixture.Repository.Info.Bounds, default),
            await fixture.Repository.QueryMapAsync(fixture.Repository.Info.Bounds, 1, default)
        })
        {
            UnderpassTopology topology = Assert.IsType<UnderpassTopology>(Assert.Single(loaded).UnderpassTopology);
            Assert.Equal(2, topology.NetworkId);
            Assert.Equal(new long[] { 10, 11 }, topology.NodeIds);
            Assert.Equal(new long[] { 10, 11 }, topology.EntranceNodeIds);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task VersionedPackagesLoadUnderpassLinksOnlyFromNewSchema(int version)
    {
        MapFeature road = TestData.Line(1, TerrainKind.Road, (100, 0), (100, 500));
        MapFeature tunnel = TestData.Line(2, TerrainKind.PedestrianUnderpassCandidate, (50, 100), (150, 100));
        tunnel = tunnel with { UnderpassRoadIds = new long[] { 1 } };
        using var fixture = new SqliteGeodataFixture([road, tunnel], null, schemaVersion: version);
        IReadOnlyList<MapFeature> loaded = await fixture.Repository.QueryAsync(fixture.Repository.Info.Bounds, default);
        MapFeature candidate = Assert.Single(loaded, feature => feature.Kind == TerrainKind.PedestrianUnderpassCandidate);
        Assert.Equal(version == 3 ? new long[] { 1 } : null, candidate.UnderpassRoadIds);
        Assert.Equal(TerrainTraversalRule.Neutral, TerrainTraversalPolicy.For(candidate.Kind));
    }

    [Theory]
    [InlineData(500, 0, 501)]
    [InlineData(100, 1, 1501)]
    [InlineData(20, 2, 5001)]
    [InlineData(5, -1, 6001)]
    public async Task DenseMapAreaRetainsFeaturesAcrossTheWholeTile(double resolution, int lod, int featureCount)
    {
        MapFeature[] features = Enumerable.Range(1, featureCount).Select(id =>
        {
            double x = 10 + id % 60 * 6;
            double y = 10 + id / 60 * 5;
            return TestData.Polygon(id, id % 2 == 0 ? TerrainKind.Forest : TerrainKind.Lake,
                x, y, x + 2, y + 2);
        }).Append(TestData.Line(featureCount + 1, TerrainKind.Road, (10, 600), (350, 600)))
            .Append(TestData.Line(featureCount + 2, TerrainKind.Road, (1000, 1000), (1100, 1100))).ToArray();
        using var fixture = new SqliteGeodataFixture(features, lod < 0 ? null : lod);

        IReadOnlyList<MapFeature> displayed = await fixture.Repository.QueryMapAsync(
            fixture.Repository.Info.Bounds, resolution, default);

        Assert.Equal(featureCount + 1, displayed.Count);
        Assert.Contains(displayed, feature => feature.Id == featureCount + 1 && feature.Kind == TerrainKind.Road);
        Assert.DoesNotContain(displayed, feature => feature.Id == featureCount + 2);
        Assert.True(features.Take(featureCount + 1).Select(feature => feature.Id).ToHashSet()
            .SetEquals(displayed.Select(feature => feature.Id)));
    }

    [Fact]
    public async Task SimplifiedDisplayCannotRemoveAnObstacleFromRouting()
    {
        using var fixture = new SqliteGeodataFixture(TestData.Polygon(1, TerrainKind.Marsh, 151, -20, 153, 700));
        Persistence.SqliteGeodataRepository repository = fixture.Repository;
        Assert.Empty(await repository.QueryMapAsync(repository.Info.Bounds, 1500, default));
        Assert.Equal(TerrainKind.Marsh, Assert.Single(await repository.QueryAsync(repository.Info.Bounds, default)).Kind);

        var planner = new GridRoutePlanner(repository, new GridGenerator(), new AStarGridPathfinder(),
            NullLogger<GridRoutePlanner>.Instance);
        await Assert.ThrowsAsync<PlanningException>(() => planner.PlanAsync(
            new[] { TestData.P(50, 150), TestData.P(260, 150) }, TestData.Options, default));
    }
}
