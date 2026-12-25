using System.Text;
using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class RouteDocumentTests
{
    [Fact]
    public async Task DownloadableExamplesOpenAndMatchTheBelarusCatalog()
    {
        RouteDocument catalog = await LoadExample("belarus.json");
        RouteDocument inputs = await LoadExample("belarus.routes.json");
        Assert.Equal(21, inputs.Entries.Count);
        Assert.Equal(catalog.Entries.Count, inputs.Entries.Count);
        foreach ((RouteDocumentEntry expected, RouteDocumentEntry actual) in catalog.Entries.Zip(inputs.Entries))
        {
            Assert.Equal(expected.Name, actual.Name);
            Assert.Equal(expected.Options, actual.Options);
            Assert.Equal(expected.Points.Select(p => p.Coordinate), actual.Points.Select(p => p.Coordinate));
            Assert.False(actual.HasResult);
        }
        RouteDocumentEntry single = Assert.Single((await LoadExample("one-route.routes.json")).Entries);
        Assert.Equal(inputs.Entries[0].Points, single.Points);
        Assert.False(single.HasResult);
        RouteDocumentEntry ready = Assert.Single((await LoadExample("ready.routes.json")).Entries);
        Assert.NotNull(Assert.Single(ready.Alternatives).ElevationProfile);
        ready.ToSnapshot().Validate();
    }

    private static async Task<RouteDocument> LoadExample(string name)
    {
        await using FileStream stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RouteFiles", name));
        return await new JsonRouteDocumentCodec().ReadAsync(stream, default);
    }

    [Fact]
    public async Task FrozenResultRoundTripPreservesAllAlternativesSelectionAndElevation()
    {
        SavedRoute snapshot = SavedRouteDirectory.ElevationSnapshot();
        RouteDocumentEntry entry = RouteDocumentEntry.FromSnapshot(snapshot, new("test-version", "test-package"));
        JsonRouteDocumentCodec codec = new();
        using MemoryStream stream = new();
        await codec.WriteAsync(stream, new([entry]), default);
        stream.Position = 0;
        RouteDocument actual = await codec.ReadAsync(stream, default);
        RouteDocumentEntry restored = Assert.Single(actual.Entries);
        Assert.Equal(JsonSerializer.Serialize(snapshot), JsonSerializer.Serialize(restored.ToSnapshot()));
        Assert.Equal(entry.Origin, restored.Origin);
    }

    [Fact]
    public async Task InputCollectionPreservesOrderDescriptionAndOptionsWithoutResults()
    {
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        RouteDocumentEntry first = RouteDocumentEntry.FromSnapshot(snapshot, null) with
        {
            Alternatives = [],
            SelectedAlternativeId = null,
            Description = "Compare the alternatives"
        };
        JsonRouteDocumentCodec codec = new();
        using MemoryStream stream = new();
        await codec.WriteAsync(stream, new([first, first with { Name = "second" }]), default);
        stream.Position = 0;
        RouteDocument actual = await codec.ReadAsync(stream, default);
        Assert.Equal(2, actual.Entries.Count);
        Assert.Equal(first.Points, actual.Entries[0].Points);
        Assert.Equal(first.Options, actual.Entries[0].Options);
        Assert.Equal(first.Description, actual.Entries[0].Description);
        Assert.False(actual.Entries[0].HasResult);
        Assert.Equal("second", actual.Entries[1].Name);
    }

    [Fact]
    public async Task LegacyCatalogImportsOrderedWaypointsAndAlwaysEnablesGasCrossings()
    {
        const string json = """
            [{"name":"Legacy","points":[{"lat":54,"lon":27},{"lat":54.001,"lon":27.002},{"lat":54.002,"lon":27.003}],"cellSizeMetres":70,"underpasses":true,"expected":"relief"}]
            """;
        RouteDocument document = await Read(json);
        RouteDocumentEntry entry = Assert.Single(document.Entries);
        Assert.Equal(3, entry.Points.Count);
        Assert.Equal(27.002, entry.Points[1].Coordinate.Longitude);
        Assert.Equal(70, entry.Options.CellSizeMetres);
        Assert.True(entry.Options.AllowExperimentalPedestrianUnderpasses);
        Assert.True(entry.Options.PreferOverheadGasCrossings);
        Assert.Equal("relief", entry.Description);
    }

    [Fact]
    public async Task PublishedVersionOneInputContractLoadsWithoutUsingSerializerDefaults()
    {
        const string json = """
            {"format":"CableRoutePlanner","version":1,"routes":[{
              "id":"22222222-2222-2222-2222-222222222222","name":"Portable input","addedUtc":"2026-12-22T00:00:00Z",
              "points":[{"id":"33333333-3333-3333-3333-333333333333","lat":54,"lon":27},
                        {"id":"44444444-4444-4444-4444-444444444444","lat":54.001,"lon":27.002}],
              "options":{"cellSizeMetres":70,"maxNodes":12345,"reserveFraction":0.2,"maxRouteLengthMetres":5000,
                         "allowExperimentalPedestrianUnderpasses":false,"preferOverheadGasCrossings":false},
              "description":"Compare","origin":null,"resultVersion":null,"result":null
            }]}
            """;
        RouteDocumentEntry entry = Assert.Single((await Read(json)).Entries);
        Assert.Equal("Portable input", entry.Name);
        Assert.Equal(27.002, entry.Points[1].Coordinate.Longitude);
        Assert.Equal(new RoutingOptions(70, 12345, 0.2, true, 5000, false), entry.Options);
        Assert.False(entry.HasResult);
    }

    [Theory]
    [InlineData("{\"format\":\"CableRoutePlanner\",\"version\":99,\"routes\":[]}")]
    [InlineData("{\"format\":\"other\",\"version\":1,\"routes\":[]}")]
    [InlineData("{\"format\":\"CableRoutePlanner\",\"version\":1,\"routes\":[]}")]
    [InlineData("[{\"name\":\"broken\",\"points\":[{\"lat\":54,\"lon\":27}],\"cellSizeMetres\":25,\"underpasses\":false}]")]
    public async Task InvalidDocumentIsRejectedAsStructuredJsonError(string json)
    {
        await Assert.ThrowsAsync<JsonException>(() => Read(json));
    }

    [Fact]
    public async Task MissingCalculationParameterIsRejectedInsteadOfUsingDefaults()
    {
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        JsonRouteDocumentCodec codec = new();
        using MemoryStream stream = new();
        await codec.WriteAsync(stream, new([RouteDocumentEntry.FromSnapshot(snapshot, null)]), default);
        string json = Encoding.UTF8.GetString(stream.ToArray());
        System.Text.Json.Nodes.JsonNode root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        root["routes"]![0]!["options"]!.AsObject().Remove("cellSizeMetres");
        await Assert.ThrowsAsync<JsonException>(() => Read(root.ToJsonString()));
    }

    [Theory]
    [InlineData("middle")]
    [InlineData("duplicate")]
    public async Task ContradictoryOrCoincidentMandatoryWaypointsAreRejected(string corruption)
    {
        SavedRoute snapshot = SavedRouteDirectory.Snapshot();
        using MemoryStream stream = new();
        await new JsonRouteDocumentCodec().WriteAsync(stream, new([RouteDocumentEntry.FromSnapshot(snapshot, null)]), default);
        System.Text.Json.Nodes.JsonNode root = System.Text.Json.Nodes.JsonNode.Parse(stream.ToArray())!;
        System.Text.Json.Nodes.JsonNode entry = root["routes"]![0]!;
        double latitude = corruption == "duplicate" ? snapshot.Points[0].Coordinate.Latitude : 54.004;
        double longitude = corruption == "duplicate" ? snapshot.Points[0].Coordinate.Longitude : 27.004;
        entry["points"]![1]!["lat"] = latitude;
        entry["points"]![1]!["lon"] = longitude;
        entry["result"]!["Points"]![1]!["Coordinate"]!["Latitude"] = latitude;
        entry["result"]!["Points"]![1]!["Coordinate"]!["Longitude"] = longitude;
        await Assert.ThrowsAsync<JsonException>(() => Read(root.ToJsonString()));
    }

    private static async Task<RouteDocument> Read(string json)
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return await new JsonRouteDocumentCodec().ReadAsync(stream, default);
    }
}
