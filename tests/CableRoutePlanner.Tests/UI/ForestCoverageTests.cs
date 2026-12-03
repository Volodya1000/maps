using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Microsoft.Data.Sqlite;
using ReactiveUI;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class ForestCoverageTests
{
    private static readonly GeoBounds PackageBounds = new(TestData.P(0, 0).Longitude, TestData.P(0, 0).Latitude,
        TestData.P(600, 600).Longitude, TestData.P(600, 600).Latitude);

    [AvaloniaTheory]
    [InlineData(200, 400, true)]
    [InlineData(300, 400, true)]
    [InlineData(400, 400, false)]
    [InlineData(700, 200, false)]
    public async Task SqliteForestInspectionHonoursPackageBoundsAndCoverageMask(double x, double y, bool covered)
    {
        using SqliteGeodataFixture fixture = CreatePackage(MaskedCoverage());
        SqliteGeodataRepository repository = new(fixture.DirectoryPath);
        GeoCoordinate coordinate = TestData.P(x, y);
        Assert.Equal(covered, repository.Info.Contains(coordinate));
        // The original source polygon deliberately crosses both coverage boundaries.
        MapFeature raw = Assert.Single(await repository.QueryAsync(
            new(coordinate.Longitude, coordinate.Latitude, coordinate.Longitude, coordinate.Latitude), default));
        Assert.Equal(ForestLeafType.Mixed, raw.ForestAttributes!.LeafType);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        MapFeature? inspected = await adapter.FindForestAsync(coordinate, default);
        if (covered)
        {
            Assert.Equal(ForestLeafType.Mixed, inspected?.ForestAttributes?.LeafType);
        }
        else
        {
            Assert.Null(inspected);
            // Outside coverage must not need to open the underlying data at all.
            File.Move(Path.Combine(fixture.DirectoryPath, "geodata.sqlite"), Path.Combine(fixture.DirectoryPath, "unavailable.sqlite"));
            Assert.Null(await adapter.FindForestAsync(coordinate, default));
        }
    }

    [AvaloniaFact]
    public async Task InFlightInspectionRechecksCoverageAfterPackageSwitch()
    {
        using SqliteGeodataFixture original = CreatePackage(null);
        using SqliteGeodataFixture replacement = CreatePackage(MaskedCoverage());
        SwitchingRepository repository = new(new SqliteGeodataRepository(original.DirectoryPath), pause: true);
        using Mapsui.UI.Avalonia.MapControl control = new();
        using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
        GeoCoordinate coordinate = TestData.P(400, 400);
        Assert.True(repository.Info.Contains(coordinate));
        Task<MapFeature?> pending = adapter.FindForestAsync(coordinate, default);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        repository.Current = new SqliteGeodataRepository(replacement.DirectoryPath);
        Assert.False(repository.Info.Contains(coordinate));
        repository.Resume();
        Assert.Null(await pending);
    }

    [AvaloniaFact]
    public async Task QueuedInspectionCannotPublishOutsideNewCoverageAndNormalTapStillAdds()
    {
        using SqliteGeodataFixture original = CreatePackage(null);
        using SqliteGeodataFixture replacement = CreatePackage(MaskedCoverage());
        SwitchingRepository repository = new(new SqliteGeodataRepository(original.DirectoryPath));
        using MapViewModel viewModel = TestData.CreateMapViewModel(new NavigationHost(),
            new PlanningSession(TestData.Planner(), TestData.AllowAllValidator), new MapAreaLoader(repository),
            new MemorySettings(), new MemoryClipboard());
        viewModel.IsForestInspectionEnabled = true;
        using Mapsui.UI.Avalonia.MapControl control = new();
        Window window = new() { Content = control, Width = 420, Height = 400 };
        window.Show();
        try
        {
            using MapsuiMapAdapter adapter = new(control, repository.Info.Bounds, repository);
            using CompositeDisposable lifetime = new();
            MapGestureBindings.Bind(viewModel, adapter, lifetime);
            adapter.SetAddMode(true);
            GeoCoordinate selected = TestData.P(400, 400);
            CentreOn(selected);
            QueuedScheduler publication = new();
            IScheduler normal = RxApp.MainThreadScheduler;
            try
            {
                RxApp.MainThreadScheduler = publication;
                Tap();
            }
            finally
            {
                RxApp.MainThreadScheduler = normal;
            }
            await publication.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("нет данных", viewModel.ForestTypeText);
            repository.Current = new SqliteGeodataRepository(replacement.DirectoryPath);
            Assert.False(viewModel.DataInfo.Contains(selected));
            publication.Run();
            Assert.Equal("нет данных", viewModel.ForestTypeText);
            Assert.Empty(viewModel.Points);

            viewModel.IsForestInspectionEnabled = false;
            GeoCoordinate normalPoint = TestData.P(200, 400);
            CentreOn(normalPoint);
            Tap();
            await HeadlessTouch.UntilAsync(() => viewModel.Points.Count == 1, "Normal tap did not add a waypoint after inspection.");
            Assert.InRange(normalPoint.DistanceTo(Assert.Single(viewModel.Points).Coordinate), 0, 0.01);

            void CentreOn(GeoCoordinate coordinate)
            {
                HeadlessTouch.Present();
                NetTopologySuite.Geometries.Coordinate centre = MapsuiMapAdapter.Project(coordinate);
                control.Map.Navigator.SetViewport(new Viewport(centre.X, centre.Y, 1, 0,
                    control.Bounds.Width, control.Bounds.Height), 0);
                HeadlessTouch.Present();
            }

            void Tap()
            {
                Point point = new(control.Bounds.Width / 2, control.Bounds.Height / 2);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                HeadlessTouch.Present();
            }
        }
        finally
        {
            window.Close();
        }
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
            Current.QueryMapAsync(bounds, metresPerPixel, cancellationToken);

        public void Resume() => _resume.TrySetResult();
    }

    private sealed class QueuedScheduler : IScheduler
    {
        private readonly HistoricalScheduler _queue = new();
        public TaskCompletionSource Scheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset Now => _queue.Now;

        public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action) =>
            Schedule(state, TimeSpan.Zero, action);

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action) =>
            Schedule(state, dueTime - Now, action);

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action)
        {
            IDisposable pending = _queue.Schedule(state, dueTime, action);
            Scheduled.TrySetResult();
            return pending;
        }

        public void Run() => _queue.Start();
    }
}
