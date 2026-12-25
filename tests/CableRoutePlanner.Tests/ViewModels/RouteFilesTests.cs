using System.Reactive.Threading.Tasks;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RouteFilesTests : ReactiveTestScope
{
    [Fact]
    public async Task StartupKeepsLibraryAndMapEmptyUntilExplicitCatalogImport()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        RouteDocumentEntry[] catalog = Enumerable.Range(1, 21).Select(index =>
            RouteDocumentEntry.FromSnapshot(snapshot, null) with { Id = Guid.NewGuid(), Name = "Example " + index }).ToArray();
        FakeFiles files = new() { Next = new(catalog) };
        MemoryData defaults = new();
        MemoryData data = new()
        {
            Info = defaults.Info with
            {
                Examples = [new("Map metadata example", snapshot.Points[0].Coordinate, snapshot.Points[^1].Coordinate)]
            }
        };
        using MapViewModel map = CreateMap(files, new SavedRoutesTests.RejectPlanner(), directory, data: data);
        Assert.Empty(map.Points);
        Assert.Empty(map.Alternatives);
        Assert.Empty(map.Files.Entries);
        Assert.Empty(directory.Store.List());
        await map.Files.Import.Execute().ToTask();
        Assert.Equal(21, map.Files.Entries.Count);
        Assert.Empty(map.Points);
        Assert.Empty(directory.Store.List());
    }

    [Fact]
    public async Task ImportAndCancelledPickerPreserveWorkingRouteAndPreviousCollection()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        directory.Store.Add(snapshot);
        FakeFiles files = new() { Next = new([RouteDocumentEntry.FromSnapshot(snapshot, null)]) };
        using MapViewModel map = CreateMap(files, new SavedRoutesTests.RejectPlanner(), directory);
        Assert.True(map.OpenSavedRoute(snapshot.Id));
        RouteAlternative selected = map.SelectedRoute!;
        await map.Files.Import.Execute().ToTask();
        Assert.Same(selected, map.SelectedRoute);
        RouteFileRow row = Assert.Single(map.Files.Entries);
        files.Next = null;
        await map.Files.Import.Execute().ToTask();
        Assert.Same(row, Assert.Single(map.Files.Entries));
        Assert.Same(selected, map.SelectedRoute);
        files.Error = new IOException("test I/O failure");
        await map.Files.Import.Execute().ToTask();
        Assert.Same(row, Assert.Single(map.Files.Entries));
        Assert.Same(selected, map.SelectedRoute);
        Assert.NotEmpty(map.Files.Status);
        files.Error = null;
        Waypoint[] invalid = snapshot.Points.ToArray();
        invalid[1] = invalid[1] with { Coordinate = invalid[0].Coordinate };
        files.Next = new([RouteDocumentEntry.FromSnapshot(snapshot, null) with { Points = invalid }]);
        await map.Files.Import.Execute().ToTask();
        Assert.Same(row, Assert.Single(map.Files.Entries));
        Assert.Same(selected, map.SelectedRoute);
    }

    [Fact]
    public async Task OpenFrozenResultDoesNotPlanAndExportNeedsNoLibrarySave()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute snapshot = SavedRouteDirectory.ElevationSnapshot();
        FakeFiles files = new() { Next = new([RouteDocumentEntry.FromSnapshot(snapshot, null)]) };
        using MapViewModel map = CreateMap(files, new SavedRoutesTests.RejectPlanner(), directory);
        await map.Files.Import.Execute().ToTask();
        Assert.True(await map.Files.Open.Execute(Assert.Single(map.Files.Entries)).ToTask());
        Assert.Equal(snapshot.SelectedAlternativeId, map.SelectedRoute!.Id);
        Assert.Equal(snapshot.Points, map.Points.Select(point => new Waypoint(point.Id, point.Coordinate)));
        await map.Files.BeginExport.Execute().ToTask();
        Assert.Single(map.Files.ExportRows, row => row.IsSelected);
        await map.Files.ExportSelection.Execute().ToTask();
        RouteDocumentEntry actual = Assert.Single(files.Written!.Entries);
        Assert.True(actual.HasResult);
        Assert.Equal(snapshot.SelectedAlternativeId, actual.SelectedAlternativeId);
        Assert.Equal(snapshot.Alternatives[1].ElevationProfile!.Samples, actual.Alternatives[1].ElevationProfile!.Samples);
        Assert.Empty(directory.Store.List());
    }

    [Fact]
    public async Task RebuildUsesDocumentOptionsWithoutChangingGlobalSettingsAndKeepsOriginalResult()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        RouteDocumentEntry entry = RouteDocumentEntry.FromSnapshot(snapshot, null) with
        {
            Options = snapshot.Options with { CellSizeMetres = 70, PreferOverheadGasCrossings = false },
            Description = "Compare alternatives after rebuilding"
        };
        FakeFiles files = new() { Next = new([entry]) };
        CapturingPlanner planner = new(snapshot);
        MemorySettings settings = new();
        using MapViewModel map = CreateMap(files, planner, directory, settings);
        await map.Files.Import.Execute().ToTask();
        RouteFileRow row = Assert.Single(map.Files.Entries);
        Assert.True(await map.Files.Rebuild.Execute(row).ToTask());
        Assert.Equal(70, planner.Options!.CellSizeMetres);
        Assert.True(planner.Options.PreferOverheadGasCrossings);
        Assert.Equal(TestData.Options, settings.Load());
        Assert.Equal(entry, row.Entry);
        Assert.NotNull(map.SelectedRoute);
        Assert.Equal(entry.Description, map.CaptureDocumentEntry().Description);
    }

    [Fact]
    public async Task CollectionExportIncludesOnlySelectedEntriesAndCanRemoveFrozenResults()
    {
        using SavedRouteDirectory directory = new();
        RouteDocumentEntry first = RouteDocumentEntry.FromSnapshot(SavedRouteDirectory.Snapshot(), null);
        FakeFiles files = new() { Next = new([first, first with { Name = "second" }]) };
        using MapViewModel map = CreateMap(files, new SavedRoutesTests.RejectPlanner(), directory);
        await map.Files.Import.Execute().ToTask();
        await map.Files.BeginExport.Execute().ToTask();
        Assert.All(map.Files.ExportRows, row => Assert.False(row.IsSelected));
        map.Files.ExportRows[1].IsSelected = true;
        map.Files.IncludeResults = false;
        await map.Files.ExportSelection.Execute().ToTask();
        RouteDocumentEntry exported = Assert.Single(files.Written!.Entries);
        Assert.Equal("second", exported.Name);
        Assert.False(exported.HasResult);
        Assert.Null(exported.SelectedAlternativeId);
        Assert.True(first.HasResult);
    }

    [Fact]
    public async Task ClearingImportedRouteRestoresGlobalSettingsForNewRoute()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        FakeFiles files = new()
        {
            Next = new([RouteDocumentEntry.FromSnapshot(snapshot, null) with
        {
            Options = snapshot.Options with { CellSizeMetres = 70 }
        }])
        };
        CapturingPlanner planner = new(snapshot);
        MemorySettings settings = new();
        using MapViewModel map = CreateMap(files, planner, directory, settings);
        await map.Files.Import.Execute().ToTask();
        await map.Files.Rebuild.Execute(Assert.Single(map.Files.Entries)).ToTask();
        settings.Save(TestData.Options with { CellSizeMetres = 55 });
        await map.ClearPoints.Execute().ToTask();
        await map.AddPoint.Execute(snapshot.Points[0].Coordinate).ToTask();
        await map.AddPoint.Execute(snapshot.Points[^1].Coordinate).ToTask();
        await map.BuildRoutes.Execute().ToTask();
        Assert.Equal(55, planner.Options!.CellSizeMetres);
    }

    [Fact]
    public async Task ExportCombinesSavedAndImportedRoutesWithoutChangingTheImportList()
    {
        using SavedRouteDirectory directory = new();
        SavedRoute saved = SavedRouteDirectory.Snapshot();
        directory.Store.Add(saved);
        RouteDocumentEntry imported = RouteDocumentEntry.FromSnapshot(saved, null) with { Id = Guid.NewGuid(), Name = "Imported" };
        FakeFiles files = new() { Next = new([imported]) };
        using MapViewModel map = CreateMap(files, new SavedRoutesTests.RejectPlanner(), directory);
        await map.Files.Import.Execute().ToTask();
        await map.Files.BeginExport.Execute().ToTask();
        Assert.Equal(2, map.Files.ExportRows.Count);
        foreach (RouteFileRow row in map.Files.ExportRows)
        {
            row.IsSelected = true;
        }
        Assert.Equal(2, map.Files.SelectionCount);
        await map.Files.ExportSelection.Execute().ToTask();
        Assert.Equal(new[] { imported.Id, saved.Id }, files.Written!.Entries.Select(entry => entry.Id));
        Assert.False(map.Files.IsExporting);
        Assert.Same(imported, Assert.Single(map.Files.Entries).Entry);
        await map.Files.BeginExport.Execute().ToTask();
        map.Files.IncludeResults = false;
        await map.Files.CancelExport.Execute().ToTask();
        await map.Files.BeginExport.Execute().ToTask();
        Assert.True(map.Files.IncludeResults);
        Assert.Equal(0, map.Files.SelectionCount);
    }

    private static MapViewModel CreateMap(FakeFiles files, IRoutePlanner planner,
        SavedRouteDirectory directory, MemorySettings? settings = null, MemoryData? data = null)
    {
        MemorySettings store = settings ?? new();
        PlanningSession session = new(planner, TestData.AllowAllValidator);
        MemoryData repository = data ?? new();
        return new(new NavigationHost(), session, new MapAreaLoader(repository),
            new RouteCalculationService(session, store, () => repository.Info.Bounds), new MemoryClipboard(),
            savedRoutes: directory.Store, routeFiles: files, settings: store);
    }

    private sealed class FakeFiles : IRouteFileService
    {
        public RouteDocument? Next { get; set; }
        public RouteDocument? Written { get; private set; }
        public IOException? Error { get; set; }
        public Task<OpenedRouteFile?> OpenAsync() => Error is { } error
            ? Task.FromException<OpenedRouteFile?>(error)
            : Task.FromResult(Next is null ? null : new OpenedRouteFile("routes.json", Next));
        public Task<bool> SaveAsync(RouteDocument document)
        {
            Written = document;
            return Task.FromResult(true);
        }
    }

    private sealed class CapturingPlanner(SavedRoute snapshot) : IRoutePlanner
    {
        public RoutingOptions? Options { get; private set; }
        public Task<IReadOnlyList<RouteAlternative>> PlanAsync(IReadOnlyList<GeoCoordinate> points,
            RoutingOptions options, CancellationToken cancellationToken)
        {
            Options = options;
            return Task.FromResult(snapshot.Alternatives);
        }
    }
}
