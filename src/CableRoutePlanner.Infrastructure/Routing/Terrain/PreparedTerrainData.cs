using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO;

namespace CableRoutePlanner.Infrastructure.Routing;

internal readonly record struct ProjectedMapFeature(MapFeature Feature, Geometry Geometry);
internal sealed record BridgeGuide(Geometry Bridge, Geometry Water, Geometry WaterSection);
internal sealed record TerrainObstacle(long Id, TerrainKind Kind, Geometry Geometry, IPreparedGeometry PreparedGeometry,
    RoadAttributes? RoadAttributes = null);

/// <summary>Read-only spatial snapshot of one loaded routing area, independent of a search or cost profile.</summary>
/// <remarks>
/// Projects each WKB once, prepares full-segment obstacle tests and mapped transition
/// corridors, and retains only area-bounded indices. Published NTS geometries must not
/// be mutated. Portal and index insertion order intentionally preserve route tie choices.
/// </remarks>
internal sealed record PreparedTerrainData
{
    public const double BridgeCorridorToleranceMetres = 2;
    private readonly record struct BridgeWaterMatch(long Id, Geometry Geometry, ProjectedMapFeature[] WaterObstacles, bool IsRecovered);

    public bool HasRoads { get; }
    public bool HasDenseForest { get; }
    public Lazy<DenseForestIndex> DenseCoverage { get; }
    // Search modes share immutable geometry and indexes, never a mutable permission.
    public bool AllowDenseForest { get; init; }
    public bool AvoidDenseForest => HasDenseForest && !AllowDenseForest;
    public LocalProjection Projection { get; }
    public IPreparedGeometry? Coverage { get; }
    public Envelope? FullyCoveredArea { get; }
    public STRtree<TerrainObstacle> Index { get; } = new();
    public (long Id, Geometry Geometry, Geometry Corridor)[] BridgeCrossingCandidates { get; }
    public BridgeGuide[] BridgeGuides { get; }
    public GasCrossingIndex GasCrossings { get; }
    public GasCrossingIndex UnderpassCrossings { get; }
    public UnderpassRoofAccess UnderpassRoofs { get; }
    public RoadContactAnalyzer RoadContacts { get; }
    public RailwayCrossingAnalyzer RailwayCrossings { get; }
    public IReadOnlyList<GridPortal> TransitionPortals { get; }

    public PreparedTerrainData(IReadOnlyList<MapFeature> features, LocalProjection projection,
        Geometry? coverage = null, Envelope? fullyCoveredArea = null)
    {
        Coverage = coverage is null ? null : PreparedGeometryFactory.Prepare(coverage);
        FullyCoveredArea = fullyCoveredArea;
        Projection = projection;
        HasRoads = features.Any(feature => feature.Kind == TerrainKind.Road);
        HasDenseForest = features.Any(feature => feature.Kind == TerrainKind.DenseForest);
        foreach (MapFeature feature in features)
        {
            // Validate even objects outside a tested segment. Unsupported data must
            // not look like a successful route through an implicitly neutral type.
            _ = TerrainTraversalPolicy.For(feature.Kind);
        }
        var reader = new WKBReader();
        ProjectedMapFeature[] input = features.Select(
            f => new ProjectedMapFeature(f, projection.Forward(reader.Read(f.Wkb)))).ToArray();
        ProjectedMapFeature[] projected = input.OrderBy(feature => feature.Feature.Id).ToArray();
        Geometry[] dense = projected.Where(item => item.Feature.Kind == TerrainKind.DenseForest)
            .Select(item => item.Geometry).ToArray();
        DenseCoverage = new(() => new DenseForestIndex(dense));
        RailwayCrossings = new(projected.Where(feature => feature.Feature.Kind is
            TerrainKind.Railway or TerrainKind.RailwayBridge or TerrainKind.RailwayTunnel)
            .Select(feature => feature.Geometry));
        GasCrossings = new GasCrossingIndex(input);
        UnderpassCrossings = new GasCrossingIndex(input, TerrainKind.PedestrianUnderpassCandidate);
        UnderpassRoofs = new UnderpassRoofAccess(input);
        BridgeCrossingCandidates = projected
            .Where(feature => feature.Feature.Kind == TerrainKind.BridgeCandidate)
            .Select(feature => (feature.Feature.Id, feature.Geometry,
                feature.Geometry.Buffer(BridgeCorridorToleranceMetres)))
            .ToArray();
        RoadContacts = new RoadContactAnalyzer(projected
            .Where(feature => feature.Feature.Kind is TerrainKind.Road or TerrainKind.BridgeCandidate)
            .Select(feature => (feature.Feature.Id, feature.Geometry)), projection);
        Geometry[] approvals = projected.Where(
            f => f.Feature.Kind == TerrainKind.ApprovedCrossing
                && !string.IsNullOrWhiteSpace(f.Feature.ApprovalId))
            .Select(f => f.Geometry)
            .ToArray();
        var waterIndex = new STRtree<ProjectedMapFeature>();
        ProjectedMapFeature[] waterObstacles = projected
            .Where(f => f.Feature.Kind is TerrainKind.River or TerrainKind.Lake)
            .ToArray();
        foreach (ProjectedMapFeature water in waterObstacles)
        {
            waterIndex.Insert(water.Geometry.EnvelopeInternal, water);
        }

        waterIndex.Build();
        BridgeWaterMatch[] bridgeFeatures = projected
            .Where(f => f.Feature.Kind == TerrainKind.BridgeCandidate)
            .Select(f => PrepareBridge(f, waterIndex, projection, reader))
            .Where(x => x.WaterObstacles.Length > 0)
            .ToArray();
        BridgeGuides = bridgeFeatures
            .SelectMany(x => x.WaterObstacles.Select(water =>
            {
                Geometry section = x.Geometry.Intersection(water.Geometry);
                return new BridgeGuide(x.Geometry, water.Geometry, section);
            }))
            .Where(x => !x.WaterSection.IsEmpty && x.WaterSection.Length > 0)
            .ToArray();
        GridPortal[] bridgePortals = bridgeFeatures
            .Select(feature => new GridPortal(feature.Geometry.Coordinates))
            .Concat(projected
                .Where(feature => feature.Feature.Kind == TerrainKind.BridgeCandidate
                    && feature.Geometry is LineString)
                .Select(feature => new GridPortal(feature.Geometry.Coordinates)))
            .Where(portal => portal.Coordinates.Length >= 2)
            .ToArray();
        Dictionary<long, Geometry> bridgeOpenings = [];
        Dictionary<long, List<Geometry>> recoveredRiverOpenings = [];
        STRtree<Geometry> waterOpenings = new();
        foreach (BridgeWaterMatch bridge in bridgeFeatures)
        {
            Geometry corridor = bridge.Geometry.Buffer(BridgeCorridorToleranceMetres);
            bridgeOpenings.Add(bridge.Id, corridor);
            if (bridge.IsRecovered)
            {
                // Source evidence covers one synthesized river, not adjacent water or roads.
                long waterId = bridge.WaterObstacles[0].Feature.Id;
                if (!recoveredRiverOpenings.TryGetValue(waterId, out List<Geometry>? recoveries))
                {
                    recoveries = [];
                    recoveredRiverOpenings.Add(waterId, recoveries);
                }

                recoveries.Add(corridor);
            }
        }

        foreach (Geometry opening in approvals.Concat(bridgeFeatures
            .Where(bridge => !bridge.IsRecovered)
            .Select(bridge => bridgeOpenings[bridge.Id])))
        {
            waterOpenings.Insert(opening.EnvelopeInternal, opening);
        }

        waterOpenings.Build();
        foreach (ProjectedMapFeature projectedFeature in projected)
        {
            MapFeature feature = projectedFeature.Feature;
            Geometry geometry = projectedFeature.Geometry;
            if (feature.Kind is TerrainKind.River or TerrainKind.Lake)
            {
                foreach (Geometry opening in waterOpenings.Query(geometry.EnvelopeInternal))
                {
                    if (geometry.Intersects(opening))
                    {
                        geometry = geometry.Difference(opening);
                    }
                }

                if (recoveredRiverOpenings.TryGetValue(feature.Id, out List<Geometry>? recoveries))
                {
                    foreach (Geometry opening in recoveries)
                    {
                        geometry = geometry.Difference(opening);
                    }
                }
            }

            if (feature.Kind == TerrainKind.BridgeCandidate)
            {
                if (!bridgeOpenings.TryGetValue(feature.Id, out Geometry? corridor))
                {
                    continue;
                }

                Index.Insert(corridor.EnvelopeInternal, new(
                    feature.Id,
                    feature.Kind,
                    corridor,
                    PreparedGeometryFactory.Prepare(corridor)));
                continue;
            }

            // A canopy mask can produce many disconnected patches for one feature.
            // Index each area separately so a short crossing only overlays its own patch.
            if (feature.Kind is TerrainKind.OpenCanopyForest or TerrainKind.DenseForest && geometry is MultiPolygon patches)
            {
                foreach (Geometry patch in patches.Geometries)
                {
                    if (!patch.IsEmpty)
                    {
                        Index.Insert(patch.EnvelopeInternal, new(feature.Id, feature.Kind, patch,
                            PreparedGeometryFactory.Prepare(patch), feature.RoadAttributes));
                    }
                }
            }
            else if (!geometry.IsEmpty)
            {
                Index.Insert(geometry.EnvelopeInternal, new(
                    feature.Id,
                    feature.Kind,
                    geometry,
                    PreparedGeometryFactory.Prepare(geometry), feature.RoadAttributes));
            }
        }

        Index.Build();

        TransitionPortals = bridgePortals.Concat(GasCrossings.Portals).ToArray();
    }

    private static BridgeWaterMatch PrepareBridge(ProjectedMapFeature bridge,
        STRtree<ProjectedMapFeature> waterIndex, LocalProjection projection, WKBReader reader)
    {
        Geometry deck = bridge.Geometry;
        ProjectedMapFeature[] waters = waterIndex.Query(deck.EnvelopeInternal)
            .Where(water => water.Geometry.Intersects(deck))
            .ToArray();
        if (bridge.Feature.WaterCrossingWkb is { } wkb
            && waters is [{ Feature.Kind: TerrainKind.River } river]
            && river.Geometry.Dimension == Dimension.Surface
            && projection.Forward(reader.Read(wkb)) is LineString { IsSimple: true, IsClosed: false } approach
            && approach.Covers(deck)
            && !river.Geometry.Intersects(approach.StartPoint)
            && !river.Geometry.Intersects(approach.EndPoint)
            && river.Geometry.Difference(deck.Buffer(BridgeCorridorToleranceMetres)).Intersects(approach))
        {
            return new(bridge.Feature.Id, approach, waters, IsRecovered: true);
        }

        return new(bridge.Feature.Id, deck, waters, IsRecovered: false);
    }
}
