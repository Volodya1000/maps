using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Application;

// Geometry is portable WKB in EPSG:4326; neither Domain nor ViewModels reference a GIS library.
public sealed record MapFeature(long Id, TerrainKind Kind, byte[] Wkb, string Name, string? ApprovalId = null, IReadOnlyList<long>? UnderpassRoadIds = null, UnderpassTopology? UnderpassTopology = null)
{
    public RoadAttributes? RoadAttributes { get; init; }
    public ForestAttributes? ForestAttributes { get; init; }

    /// <summary>Measured display bands on the original grid, clipped by this woodland's WKB.</summary>
    public IReadOnlyList<CanopyBlock> CanopyBlocks { get; init; } = [];

    /// <summary>Original OSM woodland boundary drawn above the canopy colours.</summary>
    public byte[]? ForestOutlineWkb { get; init; }

    /// <summary>Mapped bridge and connected approaches used only for the water passage.</summary>
    public byte[]? WaterCrossingWkb { get; init; }

    /// <summary>Verified OSM node identities shared by this roof perimeter and underpass entrances.</summary>
    public IReadOnlyList<long>? UnderpassRoofEntranceNodeIds { get; init; }

    /// <summary>Confirmed underground networks with geometry beneath this explicitly elevated roof.</summary>
    public IReadOnlyList<long>? UnderpassElevatedRoofNetworkIds { get; init; }
}

/// <summary>Source OSM node identities; entrances are terminal underground nodes shared with mapped surface pedestrian ways.</summary>
public sealed record UnderpassTopology(long NetworkId, IReadOnlyList<long> NodeIds, IReadOnlyList<long> EntranceNodeIds);

/// <summary>A mapped operating subway station, independent of routing terrain.</summary>
public sealed record MetroStation(long OsmId, string Name, GeoCoordinate Coordinate);

/// <summary>Display-only OSM way, independent of routing features and permissions.</summary>
public sealed record MapTrail(long OsmWayId, byte[] Wkb);

public sealed record RouteExample(string Name, GeoCoordinate Start, GeoCoordinate End);

public sealed record DataPackageInfo(
    string RegionId,
    GeoBounds Bounds,
    string Attribution,
    bool HasTerrain,
    string Status,
    GeoCoverage? Coverage = null)
{
    public IReadOnlyList<RouteExample> Examples { get; init; } = [];

    public bool HasCanopySamples { get; init; }
    public string? DatabaseIdentity { get; init; }

    public bool Contains(GeoCoordinate coordinate) => Bounds.Contains(coordinate)
        && (Coverage?.Contains(coordinate) ?? true);
}

public interface IGeodataRepository
{
    DataPackageInfo Info { get; }

    Task<CanopySample?> ReadCanopyAsync(GeoCoordinate coordinate, CancellationToken cancellationToken) =>
        Task.FromResult<CanopySample?>(null);

    Task<IReadOnlyList<MapTrail>> QueryTrailsAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MapTrail>>([]);

    Task<IReadOnlyList<MetroStation>> QueryMetroStationsAsync(
        GeoBounds bounds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MetroStation>>([]);

    Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken);

    Task<IReadOnlyList<MapFeature>> QueryLandCoverAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        QueryMapAsync(bounds, 0, cancellationToken);

    Task<IReadOnlyList<MapFeature>> QueryMapAsync(
        GeoBounds bounds,
        double metresPerPixel,
        CancellationToken cancellationToken) => QueryAsync(bounds, cancellationToken);

    async Task<IReadOnlyList<MapFeature>> QuerySettlementsAsync(
        GeoBounds bounds, double metresPerPixel, CancellationToken cancellationToken) =>
        (await QueryMapAsync(bounds, metresPerPixel, cancellationToken).ConfigureAwait(false))
        .Where(feature => feature.Kind == TerrainKind.Settlement && !string.IsNullOrWhiteSpace(feature.Name)).ToArray();
}

public sealed record MapPreviewImage(GeoBounds Bounds, byte[] Png)
{
    public byte[]? CanopyPng { get; init; }
}

public interface IMapPreviewRepository
{
    MapPreviewImage? Overview { get; }
    Task<IReadOnlyList<MapPreviewImage>> QueryPreviewsAsync(GeoBounds bounds, CancellationToken cancellationToken);
}

public interface IRoutePlanner
{
    Task<IReadOnlyList<RouteAlternative>> PlanAsync(
        IReadOnlyList<GeoCoordinate> points,
        RoutingOptions options,
        CancellationToken cancellationToken);
}

public interface IPointPlacementValidator
{
    Task ValidateAsync(GeoCoordinate coordinate, CancellationToken cancellationToken);
}

public interface IForestDisplaySettings
{
    bool ShowForestInformation { get; set; }
}

public interface ISettingsStore
{
    RoutingOptions Load();

    void Save(RoutingOptions options);
}

public enum PlanningErrorReason
{
    Unknown,
    PointOutsidePackage,
    BlockedTerrain,
    GridConnectionUnavailable,
    NoRouteInSearchArea,
    ResourceLimit,
    RouteLengthLimitExceeded,
    CoincidentWaypoints
}

public sealed record ProfileSearchFailure(string Profile, PlanningException Error);

public sealed class PlanningException : Exception
{
    public PlanningErrorReason Reason { get; }

    public TerrainKind? TerrainKind { get; }

    public double? ActualRouteLengthMetres { get; init; }

    public double? MaximumRouteLengthMetres { get; init; }

    public IReadOnlyList<ProfileSearchFailure> SearchFailures { get; init; } = [];
    public bool SearchWasIncomplete { get; init; }

    public PlanningException()
    {
    }

    public PlanningException(string message)
        : base(message)
    {
    }

    public PlanningException(string message, PlanningErrorReason reason, TerrainKind? terrainKind = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
        TerrainKind = terrainKind;
    }

    public PlanningException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public interface IPlanningSession
{
    IReadOnlyList<Waypoint> Points { get; }

    long Revision { get; }

    Task<Waypoint> AddAsync(GeoCoordinate coordinate, CancellationToken cancellationToken);

    Task MoveAsync(Guid id, GeoCoordinate coordinate, CancellationToken cancellationToken);

    void Remove(Guid id);

    void Reorder(int oldIndex, int newIndex);

    void Clear();

    void Restore(IReadOnlyList<Waypoint> points);

    Task<IReadOnlyList<RouteAlternative>> BuildAsync(RoutingOptions options, CancellationToken cancellationToken);
}
