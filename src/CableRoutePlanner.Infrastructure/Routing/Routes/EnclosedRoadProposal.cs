using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Proves only a complete simple source-road ring with no conventional exit anywhere on its boundary.</summary>
/// <remarks>Search exhaustion is only the caller's trigger. The closed barrier, coverage and absence of every
/// mapped crossing opportunity form the independent proof. Complex/multiple-road boundaries are unsupported.</remarks>
internal sealed class EnclosedRoadProposal
{
    private const double BoundaryClearanceMetres = 0.01;
    private const double ContactToleranceMetres = 0.00001;
    private readonly TerrainObstacle _road;
    private readonly Point _contact;
    public ConceptualRoadCrossing Crossing { get; }

    private EnclosedRoadProposal(TerrainObstacle road, Point contact, PreparedTerrainData terrain)
    {
        _road = road;
        _contact = contact;
        Crossing = new(new(road.Id, road.RoadAttributes!.SourceId,
            Array.AsReadOnly(road.Geometry.Coordinates.Select(terrain.Projection.Inverse).ToArray()),
            EnclosureReason.ClosedRoadBoundaryWithoutPermittedExits, road.RoadAttributes), terrain.Projection.Inverse(contact.Coordinate));
    }

    public bool Allows(TerrainObstacle road, LineString route, Point contact) =>
        road.Id == _road.Id && ReferenceEquals(road.Geometry, _road.Geometry)
        && ConceptualCrossingPolicy.IsEligibleRoad(road.RoadAttributes)
        && contact.Distance(_contact) <= ContactToleranceMetres
        && RoadContactAnalyzer.IsTransverse(road.Geometry, route, contact);

    public static IReadOnlyList<RouteAlternative>? TryCreate(IReadOnlyList<GeoCoordinate> points,
        PreparedRoutingArea area, RoutingOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (points.Count != 2 || area.Terrain.Coverage is null)
        {
            return null;
        }
        PreparedTerrainData terrain = area.Terrain;
        Coordinate[] route = points.Select(terrain.Projection.Forward).ToArray();
        LineString line = new(route);
        Envelope loaded = new(terrain.Projection.Forward(new GeoCoordinate(area.Bounds.South, area.Bounds.West)),
            terrain.Projection.Forward(new GeoCoordinate(area.Bounds.North, area.Bounds.East)));
        GeometryFactory factory = new();
        Geometry loadedInterior = factory.ToGeometry(loaded).Buffer(-BoundaryClearanceMetres);
        foreach (TerrainObstacle road in terrain.Index.Query(loaded).OrderBy(road => road.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (road.Kind != TerrainKind.Road || !ConceptualCrossingPolicy.IsEligibleRoad(road.RoadAttributes)
                || road.Geometry is not LineString { IsClosed: true, IsSimple: true, NumPoints: >= 4 } ring
                || ring.NumPoints > ConceptualCrossingPolicy.MaximumBoundaryVertices
                || Enumerable.Range(1, ring.NumPoints - 1).Any(index => ring.GetCoordinateN(index - 1).Equals2D(ring.GetCoordinateN(index))))
            {
                continue;
            }
            Polygon interior = factory.CreatePolygon(ring.Coordinates);
            Geometry reviewArea = interior.Buffer(PreparedTerrainData.BridgeCorridorToleranceMetres);
            if (!interior.IsValid || !loadedInterior.Covers(reviewArea)
                || terrain.Coverage is { } coverage && !coverage.Covers(reviewArea)
                || ring.Distance(line.StartPoint) <= BoundaryClearanceMetres
                || ring.Distance(line.EndPoint) <= BoundaryClearanceMetres
                || interior.Contains(line.StartPoint) == interior.Contains(line.EndPoint))
            {
                continue;
            }

            // All conventional methods capable of crossing a prohibited road are rejected as opportunities,
            // even when unconnected or disabled in this profile. We never infer their unusability from a grid.
            Geometry boundaryReview = ring.Buffer(PreparedTerrainData.BridgeCorridorToleranceMetres);
            if (terrain.BridgeCrossingCandidates.Any(candidate => candidate.Corridor.Intersects(ring))
                || terrain.Index.Query(boundaryReview.EnvelopeInternal).Any(obstacle =>
                    obstacle.Kind is TerrainKind.ApprovedCrossing or TerrainKind.GasPipelineCrossingCandidate
                        or TerrainKind.PedestrianUnderpassCandidate or TerrainKind.BridgeCandidate
                    && obstacle.Geometry.Intersects(boundaryReview)))
            {
                continue;
            }
            // One unambiguous transverse contact; endpoints, bends, tangencies and multiple exits are rejected.
            if (ring.Intersection(line) is not Point contact
                || !RoadContactAnalyzer.IsTransverse(ring, line, contact))
            {
                continue;
            }
            // This slice contains only the proposed road contact and ordinary ground. Independent
            // transition objects cannot be promoted into confirmed construction by a contact counter.
            if (terrain.Index.Query(line.EnvelopeInternal).Any(obstacle =>
                obstacle.Kind is TerrainKind.ApprovedCrossing or TerrainKind.BridgeCandidate
                    or TerrainKind.GasPipelineCrossingCandidate or TerrainKind.PedestrianUnderpassCandidate
                && obstacle.Geometry.Intersects(line)))
            {
                continue;
            }
            EnclosedRoadProposal proposal = new(road, contact, terrain);
            if (!ConceptualCrossingPolicy.MatchesSavedGeometry(proposal.Crossing, points))
            {
                continue;
            }
            TerrainEvaluator evaluator = new(terrain, conceptualProposal: proposal);
            if (evaluator.Evaluate(route[0], route[1]) is null)
            {
                continue;
            }
            RouteAlternativeBuilder builder = new(evaluator, new(evaluator, terrain, loaded), terrain, options);
            PlanningException? rejection = builder.Add(route, CostProfile.Defaults[0], ct);
            if (rejection is null)
            {
                ct.ThrowIfCancellationRequested();
                return builder.Complete();
            }
        }
        return null;
    }
}
