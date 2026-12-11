using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.Infrastructure.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class InfrastructureTests
{
    [Fact]
    public async Task RealPackageContainsIndexedRoadsWaterForestAndMarsh()
    {
        var data = new SqliteGeodataRepository(TestData.RealData);
        IReadOnlyList<MapFeature> all = await data.QueryAsync(data.Info.Bounds, default);
        foreach (TerrainKind kind in new[]
        {
            TerrainKind.Road,
            TerrainKind.River,
            TerrainKind.Forest,
            TerrainKind.Marsh,
            TerrainKind.BridgeCandidate
        }

        )
        {
            Assert.Contains(all, f => f.Kind == kind);
        }

        IReadOnlyList<MapFeature> subset = await data.QueryAsync(new(27.5, 53.94, 27.501, 53.941), default);
        Assert.NotEmpty(subset);
        Assert.True(subset.Count < all.Count);
        Assert.DoesNotContain(all, f => f.Kind == TerrainKind.ApprovedCrossing);
        Assert.False(data.Info.HasTerrain);
    }

    [Fact]
    public async Task DisplayQueriesSelectAppropriateDetailAndPreserveSourceIdentity()
    {
        // Arrange
        var repository = new SqliteGeodataRepository(TestData.RealData);
        GeoBounds bounds = repository.Info.Bounds;

        // Act
        IReadOnlyList<MapFeature> country = await repository.QueryMapAsync(bounds, 500, default);
        IReadOnlyList<MapFeature> local = await repository.QueryMapAsync(bounds, 5, default);
        IReadOnlyList<MapFeature> legacyDetail = await repository.QueryMapAsync(bounds, 0, default);
        IReadOnlyList<MapFeature> all = await repository.QueryAsync(bounds, default);
        HashSet<long> allIds = all.Select(feature => feature.Id).ToHashSet();

        // Assert
        Assert.NotEmpty(country);
        Assert.NotEmpty(local);
        Assert.NotEmpty(legacyDetail);
        Assert.All(country, feature => Assert.Null(feature.ApprovalId));
        // Schema 1 has no display LOD and is allowed to return the full source
        // set; schema 2 uses a smaller country-level display subset.
        Assert.True(country.Count <= all.Count);
        Assert.All(country, feature => Assert.Contains(feature.Id, allIds));
        Assert.Equal(all.Select(feature => feature.Id), local.Select(feature => feature.Id));
        Assert.Equal(all.Select(feature => feature.Id), legacyDetail.Select(feature => feature.Id));
    }

    [Fact]
    public void MissingAndCorruptedPackageAreRejected()
    {
        using var fixture = new TemporaryDirectory();
        string directory = fixture.DirectoryPath;
        Assert.Throws<PlanningException>(() => new SqliteGeodataRepository(directory));
        File.Copy(Path.Combine(TestData.RealData, "manifest.json"), Path.Combine(directory, "manifest.json"));
        File.WriteAllText(Path.Combine(directory, "geodata.sqlite"), "corrupted");
        Assert.Throws<PlanningException>(() => new SqliteGeodataRepository(directory));
    }

    [Fact]
    public void SettingsSurviveRestartAndInvalidValuesDoNotOverwriteFile()
    {
        using var fixture = new TemporaryDirectory();
        string path = Path.Combine(fixture.DirectoryPath, "settings.json");
        var store = new JsonSettingsStore(path);
        store.Save(new(35, 50000, 0.1));
        Assert.Equal(35, new JsonSettingsStore(path).Load().CellSizeMetres);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Save(new(-1)));
        Assert.Equal(35, store.Load().CellSizeMetres);
    }

    [Fact]
    public void LegacyDisabledMandatoryCrossingPreferencesAreMigratedToAlwaysOn()
    {
        using var fixture = new TemporaryDirectory();
        string path = Path.Combine(fixture.DirectoryPath, "settings.json");
        File.WriteAllText(path, "{\"PreferOverheadGasCrossings\":false,\"AllowExperimentalPedestrianUnderpasses\":false}");

        var store = new JsonSettingsStore(path);

        Assert.True(store.Load().PreferOverheadGasCrossings);
        Assert.True(store.Load().AllowExperimentalPedestrianUnderpasses);
        store.Save(store.Load());
        Assert.Contains("\"PreferOverheadGasCrossings\":true", File.ReadAllText(path));
        Assert.Contains("\"AllowExperimentalPedestrianUnderpasses\":true", File.ReadAllText(path));
    }

    [Fact]
    public void MissingSettingsLoadDefaultsButMalformedValuesAreReported()
    {
        // Arrange
        using var fixture = new TemporaryDirectory();
        string path = Path.Combine(fixture.DirectoryPath, "settings.json");
        var store = new JsonSettingsStore(path);

        // Act
        RoutingOptions missing = store.Load();
        File.WriteAllText(path, "not-json");
        PlanningException malformed = Assert.Throws<PlanningException>(() => store.Load());
        File.WriteAllText(path, "null");
        PlanningException nullSettings = Assert.Throws<PlanningException>(() => store.Load());
        File.WriteAllText(path, "{\"CellSizeMetres\":-1}");
        PlanningException invalid = Assert.Throws<PlanningException>(() => store.Load());
        string persisted = File.ReadAllText(path);

        // Assert
        Assert.Equal(new RoutingOptions().CellSizeMetres, missing.CellSizeMetres);
        Assert.True(missing.AllowExperimentalPedestrianUnderpasses);
        Assert.IsType<JsonException>(malformed.InnerException);
        Assert.IsType<JsonException>(nullSettings.InnerException);
        Assert.IsType<ArgumentOutOfRangeException>(invalid.InnerException);
        Assert.Equal("{\"CellSizeMetres\":-1}", persisted);
    }

    [Fact]
    public async Task RealOsmRoadWithoutMappedTransitionOffersOverhead()
    {
        var data = new SqliteGeodataRepository(TestData.RealData);
        var planner = new GridRoutePlanner(data, new GridGenerator(), new AStarGridPathfinder(),
            NullLogger<GridRoutePlanner>.Instance);
        // The selected real-package segment has no mapped bridge or gas-pipeline transition.
        RouteAlternative route = Assert.Single(await planner.PlanAsync(
            [new(53.9490, 27.5180), new(53.9500, 27.5190)], new(25), default));
        Assert.True(route.IsConceptual);
        Assert.True(route.Metrics.ProposedOverheadCrossings > 0);
        Assert.Equal(0, route.Metrics.PotentialBridgeCrossings);
        Assert.Equal(0, route.Metrics.PotentialGasPipelineCrossings);
    }
}
