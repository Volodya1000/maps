using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI.MapAdapters;
using Mapsui;
using Mapsui.Layers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ForestCoverageTests
{
    private static readonly GeoBounds PackageBounds = new(TestData.P(0, 0).Longitude, TestData.P(0, 0).Latitude,
        TestData.P(600, 600).Longitude, TestData.P(600, 600).Latitude);

    [AvaloniaFact]
    public async Task SqliteLabelsStayInsideSourcePolygonPackageBoundsAndCoverageMask()
    {
        using SqliteGeodataFixture fixture = CreatePackage(MaskedCoverage());
        SqliteGeodataRepository repository = new(fixture.DirectoryPath);
        MapFeature raw = Assert.Single(await repository.QueryAsync(PackageBounds, default));
        Assert.Equal(ForestLeafType.Mixed, raw.ForestAttributes!.LeafType);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        MapAnnotationLayer layer = Assert.Single(control.Map.Layers.OfType<MapAnnotationLayer>());
        IFeature[] labels = await MapAnnotationRenderingTests.LoadOverlayAsync(layer, Fetch());
        IFeature label = Assert.Single(labels, feature => ForestLabelTests.Texts([feature]).Length > 0);
        Assert.Equal("Смешанный лес", Assert.Single(ForestLabelTests.Texts([label])));
        (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(label.Extent!.Centroid.X, label.Extent.Centroid.Y);
        Assert.True(repository.Info.Contains(new(latitude, longitude)));
        Assert.True(new NetTopologySuite.IO.WKBReader().Read(raw.Wkb).Covers(new NetTopologySuite.Geometries.Point(longitude, latitude)));
        foreach (GeoCoordinate outside in new[] { TestData.P(400, 400), TestData.P(700, 200) })
        {
            Assert.False(repository.Info.Contains(outside));
            NetTopologySuite.Geometries.Coordinate point = MapsuiMapAdapter.Project(outside);
            using SkiaSharp.SKBitmap bitmap = MapAnnotationRenderingTests.Render(new Viewport(point.X, point.Y, 1, 0, 8, 8), layer);
            Assert.DoesNotContain(bitmap.Pixels, pixel => pixel.Alpha > 0);
        }
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LegacySqlitePackagesKeepTheForestUnlabelled(int schemaVersion)
    {
        using SqliteGeodataFixture fixture = new([TestData.Polygon(1, TerrainKind.Forest, 0, 0, 600, 600)], null,
            bounds: PackageBounds, schemaVersion: schemaVersion);
        SqliteGeodataRepository repository = fixture.Repository;
        Assert.Equal(TerrainKind.Forest, Assert.Single(await repository.QueryMapAsync(PackageBounds, 1, default)).Kind);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        MapAnnotationLayer layer = Assert.Single(control.Map.Layers.OfType<MapAnnotationLayer>());
        // An empty cache and a completed query with no labels look identical.
        // Await this request before inspecting the layer or deleting the package.
        FetchInfo fetch = Fetch();
        layer.SetFeatures((await layer.DataSource!.GetFeaturesAsync(fetch)).ToArray());
        Assert.Empty(ForestLabelTests.Texts(layer.GetFeatures(fetch.Extent, fetch.Resolution)));
    }

    [AvaloniaFact]
    public async Task InFlightLabelsAreDiscardedAfterPackageSwitch()
    {
        using SqliteGeodataFixture original = CreatePackage(null);
        using SqliteGeodataFixture replacement = CreatePackage(MaskedCoverage());
        SwitchingRepository repository = new(new SqliteGeodataRepository(original.DirectoryPath), pause: true);
        MapAnnotationFeatureProvider provider = new(repository);
        Task<IEnumerable<IFeature>> pending = provider.GetFeaturesAsync(Fetch());
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        repository.Current = new SqliteGeodataRepository(replacement.DirectoryPath);
        repository.Resume();
        Assert.Empty(await pending);
    }

    [AvaloniaFact]
    public async Task AlreadyFetchedLabelsCannotPublishAfterPackageSwitchAndReplacementIsClipped()
    {
        using SqliteGeodataFixture original = CreatePackage(null);
        using SqliteGeodataFixture replacement = CreatePackage(MaskedCoverage());
        SwitchingRepository repository = new(new SqliteGeodataRepository(original.DirectoryPath));
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        MapAnnotationLayer layer = Assert.Single(control.Map.Layers.OfType<MapAnnotationLayer>());
        // Fetch has completed, but its result is still queued for cache publication.
        IFeature[] queued = (await layer.DataSource!.GetFeaturesAsync(Fetch())).ToArray();
        Assert.Single(ForestLabelTests.Texts(queued));
        repository.Current = new SqliteGeodataRepository(replacement.DirectoryPath);
        layer.SetFeatures(queued);
        Assert.Empty(ForestLabelTests.Texts(layer.GetFeatures(Fetch().Extent, 1)));
        layer.SetFeatures((await layer.DataSource.GetFeaturesAsync(Fetch())).ToArray());
        IFeature label = Assert.Single(layer.GetFeatures(Fetch().Extent, 1), feature => ForestLabelTests.Texts([feature]).Length > 0);
        (double longitude, double latitude) = Mapsui.Projections.SphericalMercator.ToLonLat(label.Extent!.Centroid.X, label.Extent.Centroid.Y);
        Assert.True(repository.Info.Contains(new(latitude, longitude)));
        // A second switch invalidates labels already present in the render cache too.
        repository.Current = new SqliteGeodataRepository(original.DirectoryPath);
        Assert.Empty(ForestLabelTests.Texts(layer.GetFeatures(Fetch().Extent, 1)));
    }

    private static FetchInfo Fetch()
    {
        NetTopologySuite.Geometries.Coordinate first = MapsuiMapAdapter.Project(TestData.P(0, 0));
        NetTopologySuite.Geometries.Coordinate last = MapsuiMapAdapter.Project(TestData.P(1000, 1000));
        return new(new MSection(new MRect(first.X, first.Y, last.X, last.Y), 1));
    }

    private static GeoCoverage MaskedCoverage() => new([
        TestData.P(0, 0), TestData.P(600, 0), TestData.P(600, 300), TestData.P(300, 300),
        TestData.P(300, 600), TestData.P(0, 600), TestData.P(0, 0)]);

    private static SqliteGeodataFixture CreatePackage(GeoCoverage? coverage)
    {
        SqliteGeodataFixture fixture = new([TestData.Polygon(1, TerrainKind.Forest, 100, 100, 900, 500)],
            null, coverage: coverage, bounds: PackageBounds);
        try
        {
            string database = Path.Combine(fixture.DirectoryPath, "geodata.sqlite");
            using (SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE features ADD COLUMN source_id TEXT NOT NULL DEFAULT 'way/1';
                    CREATE TABLE forest_attributes(feature_id INTEGER PRIMARY KEY REFERENCES features(id),leaf_type INTEGER NOT NULL);
                    INSERT INTO forest_attributes VALUES(1,3);
                    """;
                command.ExecuteNonQuery();
            }
            string manifestPath = Path.Combine(fixture.DirectoryPath, "manifest.json");
            JsonNode manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            manifest["forest_attributes_version"] = 1;
            manifest["database_sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database)));
            File.WriteAllText(manifestPath, manifest.ToJsonString());
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    private sealed class SwitchingRepository(IGeodataRepository current, bool pause = false) : IGeodataRepository
    {
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IGeodataRepository Current { get; set; } = current;
        public DataPackageInfo Info => Current.Info;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken)
        {
            IReadOnlyList<MapFeature> features = await Current.QueryAsync(bounds, cancellationToken);
            Started.TrySetResult();
            if (pause)
            {
                await _resume.Task.WaitAsync(cancellationToken);
            }
            return features;
        }

        public Task<IReadOnlyList<MapFeature>> QueryMapAsync(GeoBounds bounds, double metresPerPixel, CancellationToken cancellationToken) =>
            QueryAsync(bounds, cancellationToken);

        public void Resume() => _resume.TrySetResult();
    }

}
