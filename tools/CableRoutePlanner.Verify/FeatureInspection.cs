using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Verify;

internal static class FeatureInspection
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static async Task RunAsync(IGeodataRepository repository, string directory, string output)
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
        IReadOnlyList<MapFeature> features = await repository.QueryAsync(repository.Info.Bounds, default).ConfigureAwait(false);
        IReadOnlyList<MapTrail> trails = await repository.QueryTrailsAsync(repository.Info.Bounds, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            attribution = repository.Info.Attribution,
            schemaVersion = manifest.RootElement.GetProperty("schema_version").GetInt32(),
            terrainKinds = Enum.GetNames<TerrainKind>(),
            trails = trails.Select(trail => new { osmWayId = trail.OsmWayId, wkbBytes = trail.Wkb.Length }),
            features = features.Select(feature => new
            {
                id = feature.Id,
                kind = feature.Kind.ToString(),
                name = feature.Name,
                approvalId = feature.ApprovalId,
                wkbBytes = feature.Wkb.Length,
                roadAttributes = feature.RoadAttributes is { } road ? new
                {
                    sourceId = road.SourceId,
                    surface = road.Surface.ToString(),
                    surfaceValue = road.SurfaceValue,
                    direction = road.Direction.ToString(),
                    totalLanes = road.TotalLanes,
                    forwardLanes = road.ForwardLanes,
                    backwardLanes = road.BackwardLanes,
                    centreLanes = road.CentreLanes,
                    conflicts = road.Conflicts,
                    sourceTags = road.SourceTags
                } : null,
                forestAttributes = feature.ForestAttributes is { } forest ? new
                {
                    leafType = forest.LeafType.ToString(),
                    sourceId = forest.SourceId
                } : null,
                underpassRoadIds = feature.UnderpassRoadIds,
                underpassTopology = feature.UnderpassTopology is { } topology ? new
                {
                    networkId = topology.NetworkId,
                    nodeIds = topology.NodeIds,
                    entranceNodeIds = topology.EntranceNodeIds
                } : null
            })
        }, JsonOptions)).ConfigureAwait(false);
    }
}
