using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Checks a complete segment against prepared spatial data and returns measured engineering facts.</summary>
/// <remarks>
/// The search uses projected lengths; final metrics use geodesic lengths with bounded
/// terrain scaling. Geometry preparation and whole-route postprocessing have separate
/// owners. A null result always means the segment is inadmissible.
/// </remarks>
internal sealed class TerrainEvaluator
{
    private readonly GeometryFactory _factory = new();
    private readonly TerrainRules _rules;
    private readonly bool _exploreOverhead;
    private readonly bool _measureBuiltUp;
    private readonly bool _preferGas;
    private readonly bool _allowUnderpasses;
    public PreparedTerrainData Terrain { get; }
    private readonly IReadOnlyList<EnclosedRoadProposal> _conceptualProposals;
    public IReadOnlyList<ConceptualRoadCrossing> ConceptualCrossings { get; }

    public TerrainEvaluator(PreparedTerrainData terrain, TerrainRules? rules = null, bool preferGas = false, bool allowUnderpasses = false,
        IReadOnlyList<EnclosedRoadProposal>? conceptualProposals = null, bool exploreOverhead = false, bool measureBuiltUp = false)
    {
        Terrain = terrain;
        _exploreOverhead = exploreOverhead;
        _measureBuiltUp = measureBuiltUp;
        _rules = rules ?? new TerrainRules();
        _preferGas = preferGas;
        _allowUnderpasses = allowUnderpasses;
        _conceptualProposals = conceptualProposals ?? [];
        ConceptualCrossings = _conceptualProposals.Select(proposal => proposal.Crossing).ToArray();
    }

    public TerrainEvaluator(IReadOnlyList<MapFeature> features, LocalProjection projection,
        TerrainRules? rules = null, bool preferGas = false, Geometry? coverage = null, Envelope? fullyCoveredArea = null, bool allowUnderpasses = false)
        : this(new PreparedTerrainData(features, projection, coverage, fullyCoveredArea), rules, preferGas, allowUnderpasses) { }

    /// <summary>Returns complete segment facts with geodesic length, or null when coverage or policy forbids it.</summary>
    public EdgeEvaluation? Evaluate(Coordinate a, Coordinate b, LineString? routeContext = null)
        => Evaluate(a, b, useProjectedLength: false, traversingUnderpassPortal: true, routeContext);

    /// <summary>Uses planar metres; a mapped underground network may be entered only through its portal graph.</summary>
    public EdgeEvaluation? EvaluateForSearch(Coordinate a, Coordinate b, bool traversingUnderpassPortal = false)
        => Evaluate(a, b, useProjectedLength: true, traversingUnderpassPortal);

    private EdgeEvaluation? Evaluate(Coordinate a, Coordinate b, bool useProjectedLength, bool traversingUnderpassPortal,
        LineString? routeContext = null)
    {
        LineString line = _factory.CreateLineString([a, b]);
        if (Terrain.Coverage is not null && !(Terrain.FullyCoveredArea?.Covers(line.EnvelopeInternal) ?? false)
            && !Terrain.Coverage.Covers(line))
        {
            return null;
        }
        var contribution = new TerrainContribution();
        SortedSet<long>? gasCandidates = null;
        SortedSet<long>? underpassCandidates = null;
        HashSet<long>? gasRoads = null;
        List<RoadCrossingEvidence>? roadCrossingEvents = null;
        IList<TerrainObstacle> candidates = Terrain.Index.Query(line.EnvelopeInternal);
        if (Terrain.AvoidDenseForest)
        {
            foreach (TerrainObstacle candidate in candidates)
            {
                if (candidate.Kind == TerrainKind.DenseForest && candidate.PreparedGeometry.Intersects(line))
                {
                    return null;
                }
            }
        }
        foreach (TerrainObstacle obstacle in candidates)
        {
            // Open canopy has no search penalty. Measure it only on the final route.
            if (obstacle.Kind == TerrainKind.DenseForest
                || useProjectedLength && obstacle.Kind == TerrainKind.OpenCanopyForest)
            {
                continue;
            }
            Geometry geometry = obstacle.Geometry;
            if (!obstacle.PreparedGeometry.Intersects(line))
            {
                continue;
            }

            ITerrainRule rule = _rules.Get(obstacle.Kind);
            if (rule.Blocks)
            {
                bool matchedRoof = _allowUnderpasses && Terrain.UnderpassRoofs.MatchesContact(obstacle, line, traversingUnderpassPortal);
                if (!TerrainTraversalPolicy.AllowsUnderpassRoofContact(obstacle.Kind, matchedRoof))
                {
                    return null;
                }

                continue;
            }

            // Explicitly registered passive objects need no overlay operation.
            // Gas candidates contribute only through their local road match below.
            if (TerrainTraversalPolicy.For(obstacle.Kind) == TerrainTraversalRule.Neutral
                || obstacle.Kind == TerrainKind.GasPipelineCrossingCandidate)
            {
                continue;
            }

            Geometry intersection = obstacle.PreparedGeometry.Covers(line)
                ? line
                : geometry.Intersection(line);
            if (obstacle.Kind == TerrainKind.Road)
            {
                foreach (Point crossing in TerrainRules.PointComponents(intersection))
                {
                    long[] bridgeCandidates = Terrain.BridgeCrossingCandidates
                        .Where(candidate => candidate.Geometry.Intersects(geometry)
                            && candidate.Corridor.Covers(crossing))
                        .Select(candidate => candidate.Id)
                        .ToArray();
                    IReadOnlyList<long> gasCandidateIds = Terrain.GasCrossings.UsedBy(line, geometry, intersection, crossing);
                    bool conceptual = _conceptualProposals.Any(proposal => proposal.Allows(obstacle, routeContext ?? line, crossing));
                    // A proposal selected after ordinary graph search must not enter an unverified underground network.
                    IReadOnlyList<long> underpassCandidateIds = _allowUnderpasses && !conceptual
                        ? Terrain.UnderpassCrossings.UsedBy(line, geometry, intersection, crossing, obstacle.Id, traversingUnderpassPortal)
                        : [];
                    bool underpass = underpassCandidateIds.Count > 0;
                    bool permittedByExistingRoadCrossing = TerrainTraversalPolicy.AllowsRoadCrossing(
                        bridgeCandidates.Length > 0, gasCandidateIds.Count > 0);
                    bool directSurface = RoadContactAnalyzer.AllowsDirectSurfaceCrossing(
                        obstacle.RoadAttributes, geometry, routeContext ?? line, crossing);
                    // Only the exploratory graph can propose an as-yet unbound contact.
                    // A fresh evaluator with exact witnesses verifies every retained segment.
                    if (_exploreOverhead && !directSurface && !permittedByExistingRoadCrossing && !underpass)
                    {
                        conceptual = RoadContactAnalyzer.IsTransverse(geometry, line, crossing, overhead: true);
                    }
                    if (!permittedByExistingRoadCrossing
                        && !directSurface
                        && !conceptual
                        && !TerrainTraversalPolicy.AllowsPedestrianUnderpass(_allowUnderpasses, underpass))
                    {
                        return null;
                    }

                    contribution.BridgeCandidates.UnionWith(bridgeCandidates);
                    if (gasCandidateIds.Count > 0)
                    {
                        gasCandidates ??= [];
                        gasRoads ??= [];
                        gasCandidates.UnionWith(gasCandidateIds);
                        gasRoads.Add(obstacle.Id);
                    }
                    if (underpassCandidateIds.Count > 0 && !permittedByExistingRoadCrossing)
                    {
                        underpassCandidates ??= [];
                        underpassCandidates.UnionWith(underpassCandidateIds);
                    }

                    RoadCrossingKind? crossingKind = gasCandidateIds.Count > 0
                        ? RoadCrossingKind.OverheadGasPipeline
                        : underpassCandidateIds.Count > 0 && !permittedByExistingRoadCrossing
                            ? RoadCrossingKind.PedestrianUnderpass
                            : bridgeCandidates.Length > 0 ? RoadCrossingKind.Bridge
                                : directSurface ? obstacle.RoadAttributes!.Surface == RoadSurface.Dirt
                                    ? RoadCrossingKind.DirectDirt : RoadCrossingKind.DirectSand
                                    : conceptual ? RoadCrossingKind.ConceptualOverhead : null;
                    if (crossingKind.HasValue)
                    {
                        roadCrossingEvents ??= [];
                        roadCrossingEvents.Add(new(obstacle.Id, crossingKind.Value, crossing.Coordinate));
                    }
                }
            }

            rule.Apply(intersection, obstacle.Id, contribution);
        }

        double projectedLength = line.Length;
        double length = useProjectedLength
            ? projectedLength
            : Terrain.Projection.Inverse(a).DistanceTo(Terrain.Projection.Inverse(b));
        double scale = projectedLength > 0 ? length / projectedLength : 1;
        // Layers may overlap; each separate layer is bounded by segment length.
        // Scale planar metres to the chosen length metric, then clamp once more
        // because geodesic conversion can introduce a rounding excess.
        double ScaledTerrainLength(double measured) => Math.Min(Math.Min(measured, projectedLength) * scale, length);
        return new(
            length,
            ScaledTerrainLength(contribution.Forest),
            ScaledTerrainLength(contribution.Field),
            ScaledTerrainLength(contribution.Clearing),
            contribution.Roads.ToArray(),
            contribution.Crossings.ToArray(),
            contribution.BridgeCandidates.ToArray(),
            gasCandidates?.ToArray() ?? [],
            underpassCandidates?.ToArray() ?? [],
            roadCrossingEvents?.ToArray() ?? [],
            gasRoads?.Count ?? 0,
            _preferGas)
        {
            BuiltUpMetres = _measureBuiltUp ? ScaledTerrainLength(BuildingExposure.Measure(Terrain, a, b)) : 0,
            DenseForest = Terrain.AllowDenseForest ? ScaledTerrainLength(Terrain.DenseCoverage.Value.Measure(line)) : 0,
            OpenCanopyForest = ScaledTerrainLength(contribution.OpenCanopyForest)
        };
    }
}
