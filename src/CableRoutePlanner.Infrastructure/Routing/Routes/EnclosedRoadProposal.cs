using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using System.Collections.ObjectModel;
using System.Globalization;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Builds a separate road proposal after ordinary search, retaining its actual evidence kind.</summary>
/// <remarks>A closed-ring witness proves enclosure; a local open-road witness records only failed ordinary search.</remarks>
internal sealed class EnclosedRoadProposal
{
    private const double BoundaryClearanceMetres = 0.01;
    private const double ContactToleranceMetres = 0.00001;
    private readonly TerrainObstacle _road;
    private readonly Point _contact;
    public ConceptualRoadCrossing Crossing { get; }

    private EnclosedRoadProposal(TerrainObstacle road, Point contact, PreparedTerrainData terrain, EnclosureReason reason,
        Coordinate[]? boundary = null)
    {
        _road = road;
        _contact = contact;
        RoadAttributes attributes = road.RoadAttributes ?? new(
            string.Create(CultureInfo.InvariantCulture, $"feature/{road.Id}"), RoadSurface.Unknown, null, RoadDirection.Unknown,
            null, null, null, null, [], "{}");
        Crossing = new(new(road.Id, attributes.SourceId,
            Array.AsReadOnly((boundary ?? road.Geometry.Coordinates).Select(terrain.Projection.Inverse).ToArray()),
            reason, attributes), terrain.Projection.Inverse(contact.Coordinate));
    }

    public bool Allows(TerrainObstacle road, LineString route, Point contact) =>
        road.Id == _road.Id && ReferenceEquals(road.Geometry, _road.Geometry)
        && (Crossing.Witness.Reason == EnclosureReason.RoadAfterConventionalSearch
            || (Crossing.Witness.Reason == EnclosureReason.LocalRoadAfterConventionalSearch
            ? ConceptualCrossingPolicy.IsEligibleLocalRoad(road.RoadAttributes)
            : ConceptualCrossingPolicy.IsEligibleRoad(road.RoadAttributes)))
        && contact.Distance(_contact) <= ContactToleranceMetres
        && RoadContactAnalyzer.IsTransverse(road.Geometry, route, contact,
            overhead: Crossing.Witness.Reason == EnclosureReason.RoadAfterConventionalSearch);

    public static IReadOnlyList<RouteAlternative>? TryCreate(IReadOnlyList<GeoCoordinate> points,
        PreparedRoutingArea area, RoutingOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (points.Count < 2)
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
        if (points.Count > 2)
        {
            return TryCreateFallback(points, terrain, line, loaded, options, ct);
        }
        foreach (TerrainObstacle road in terrain.Index.Query(loaded).OrderBy(road => road.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (road.Kind != TerrainKind.Road
                || road.Geometry is not LineString { IsSimple: true, NumPoints: >= 2 } ring
                || ring.NumPoints > ConceptualCrossingPolicy.MaximumBoundaryVertices
                || Enumerable.Range(1, ring.NumPoints - 1).Any(index => ring.GetCoordinateN(index - 1).Equals2D(ring.GetCoordinateN(index))))
            {
                continue;
            }
            bool local = !ring.IsClosed;
            EnclosureReason reason = local ? EnclosureReason.LocalRoadAfterConventionalSearch
                : EnclosureReason.ClosedRoadBoundaryWithoutPermittedExits;
            Geometry reviewArea;
            if (local)
            {
                if (!ConceptualCrossingPolicy.IsEligibleLocalRoad(road.RoadAttributes))
                {
                    continue;
                }
                // Review the whole proposed line without asserting that this open road encloses a component.
                reviewArea = line.Buffer(PreparedTerrainData.BridgeCorridorToleranceMetres);
            }
            else
            {
                if (terrain.Coverage is null || !ConceptualCrossingPolicy.IsEligibleRoad(road.RoadAttributes)
                    || ring.NumPoints < 4)
                {
                    continue;
                }
                Polygon interior = factory.CreatePolygon(ring.Coordinates);
                if (!interior.IsValid || interior.Contains(line.StartPoint) == interior.Contains(line.EndPoint))
                {
                    continue;
                }
                reviewArea = interior.Buffer(PreparedTerrainData.BridgeCorridorToleranceMetres);
            }
            if (!loadedInterior.Covers(reviewArea)
                || terrain.Coverage is { } coverage && !coverage.Covers(reviewArea)
                || ring.Distance(line.StartPoint) <= BoundaryClearanceMetres
                || ring.Distance(line.EndPoint) <= BoundaryClearanceMetres)
            {
                continue;
            }

            // Reject mapped opportunities even when disabled in this profile. For an enclosure inspect its
            // entire boundary; for a local proposal inspect the full proposed corridor, without a global claim.
            Geometry boundaryReview = local ? reviewArea : ring.Buffer(PreparedTerrainData.BridgeCorridorToleranceMetres);
            if (terrain.BridgeCrossingCandidates.Any(candidate => candidate.Corridor.Intersects(local ? boundaryReview : ring))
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
            EnclosedRoadProposal proposal = new(road, contact, terrain, reason);
            if (!ConceptualCrossingPolicy.MatchesSavedGeometry(proposal.Crossing, points))
            {
                continue;
            }
            TerrainEvaluator evaluator = new(terrain, conceptualProposals: [proposal]);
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
        return TryCreateFallback(points, terrain, line, loaded, options, ct);
    }

    private static ReadOnlyCollection<RouteAlternative>? TryCreateFallback(IReadOnlyList<GeoCoordinate> points,
        PreparedTerrainData terrain, LineString line, Envelope loaded, RoutingOptions options, CancellationToken ct)
    {
        List<EnclosedRoadProposal> proposals = [];
        for (int leg = 1; leg < points.Count; leg++)
        {
            ct.ThrowIfCancellationRequested();
            if (points[leg - 1] == points[leg])
            {
                continue;
            }
            GeoCoordinate[] endpoints = [points[leg - 1], points[leg]];
            LineString segment = new(endpoints.Select(terrain.Projection.Forward).ToArray());
            if (!AddFallbackContacts(endpoints, terrain, segment, options, proposals, ct))
            {
                return null;
            }
        }
        if (proposals.Count == 0 || terrain.Index.Query(line.EnvelopeInternal).Any(obstacle =>
            obstacle.Kind == TerrainKind.ApprovedCrossing
            && obstacle.Geometry.Intersects(line)))
        {
            return null;
        }
        TerrainEvaluator evaluator = new(terrain, allowUnderpasses: options.AllowExperimentalPedestrianUnderpasses,
            conceptualProposals: proposals);
        for (int vertex = 1; vertex < line.NumPoints; vertex++)
        {
            if (evaluator.Evaluate(line.GetCoordinateN(vertex - 1), line.GetCoordinateN(vertex)) is null)
            {
                return null;
            }
        }
        RouteAlternativeBuilder builder = new(evaluator, new(evaluator, terrain, loaded), terrain, options);
        return builder.Add(line.Coordinates, CostProfile.Defaults[0], ct) is null ? builder.Complete() : null;
    }

    private static bool AddFallbackContacts(IReadOnlyList<GeoCoordinate> points, PreparedTerrainData terrain,
        LineString line, RoutingOptions options, List<EnclosedRoadProposal> proposals, CancellationToken ct)
    {
        foreach (TerrainObstacle road in terrain.Index.Query(line.EnvelopeInternal).OrderBy(road => road.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (road.Kind != TerrainKind.Road || !road.Geometry.Intersects(line))
            {
                continue;
            }
            Geometry intersection = road.Geometry.Intersection(line);
            if (intersection.Dimension != Dimension.Point)
            {
                return false;
            }
            foreach (Point contact in TerrainRules.PointComponents(intersection))
            {
                if (RoadContactAnalyzer.AllowsDirectSurfaceCrossing(road.RoadAttributes, road.Geometry, line, contact)
                    || terrain.BridgeCrossingCandidates.Any(candidate => candidate.Geometry.Intersects(road.Geometry)
                        && candidate.Corridor.Covers(contact))
                    || terrain.GasCrossings.UsedBy(line, road.Geometry, intersection, contact).Count > 0
                    || options.AllowExperimentalPedestrianUnderpasses
                        && terrain.UnderpassCrossings.UsedBy(line, road.Geometry, intersection, contact, road.Id,
                            includeNetworkCandidates: false).Count > 0)
                {
                    continue;
                }
                if (!RoadContactAnalyzer.IsTransverse(road.Geometry, line, contact, overhead: true))
                {
                    return false;
                }
                EnclosedRoadProposal proposal = new(road, contact, terrain, EnclosureReason.RoadAfterConventionalSearch,
                    RoadContactAnalyzer.ContactBoundary(road.Geometry, contact));
                if (!ConceptualCrossingPolicy.MatchesSavedGeometry(proposal.Crossing, points))
                {
                    return false;
                }
                proposals.Add(proposal);
            }
        }
        return true;
    }
}
