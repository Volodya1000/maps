using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using System.Collections.ObjectModel;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Validates and measures completed paths, retaining distinct alternatives and all profile failures.</summary>
/// <remarks>
/// One instance belongs to one calculation. Costs are summed per segment while
/// object counts retain distinct IDs while underground passages retain separate
/// route visits. Profiles retain their
/// declared order; gas preference is a stable partition applied only at completion.
/// </remarks>
internal sealed class RouteAlternativeBuilder(
    TerrainEvaluator evaluator,
    RouteGeometryPostProcessor postProcessor,
    PreparedTerrainData terrain,
    RoutingOptions options)
{
    private const double RoadContactStationToleranceMetres = 0.001;
    private readonly LocalProjection projection = terrain.Projection;
    private List<RouteAlternative> result = [];
    private readonly List<ProfileSearchFailure> failures = [];

    public void RecordFailure(CostProfile profile, PlanningException error) =>
        failures.Add(new(profile.Name, error));

    /// <summary>Rechecks every final segment; returns a structured length rejection or retains a distinct alternative.</summary>
    /// <returns>A length-limit error, or null for an accepted path or a suppressed duplicate corridor.</returns>
    public PlanningException? Add(IReadOnlyList<Coordinate> route, CostProfile profile, CancellationToken ct)
    {
        RouteAlternative? alternative = Measure(route, profile, ct, out PlanningException? rejection);
        if (alternative is not null)
        {
            result.Add(alternative);
        }
        return rejection;
    }

    /// <summary>Trials can hit an obstacle. Reject just the trial, without granting new crossing permissions.</summary>
    internal RouteAlternative? Measure(IReadOnlyList<Coordinate> route, CostProfile profile,
        CancellationToken ct, out PlanningException? rejection, bool trial = false, RouteAlternative? locallyDistinctFrom = null)
    {
        rejection = null;
        if (route.Count < 2)
        {
            throw new PlanningException("Все точки совпадают. Установите разные точки.");
        }

        double length = 0, forest = 0, denseForest = 0, field = 0, cost = 0;
        var crossings = new HashSet<long>();
        var bridgeCandidates = new HashSet<long>();
        HashSet<long> gasCandidates = [];
        HashSet<long> underpassCandidates = [];
        List<RoadCrossingEvent> roadCrossingEvents = [];
        Dictionary<(long RoadId, RoadCrossingKind Kind), (double Station, int Segment)> lastContactStations = [];
        double projectedOffset = 0;
        for (int i = 1; i < route.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Adjacent vertices distinguish a crossing split across two edges from
            // a touch. Distant return visits must not change this local decision.
            int firstContextVertex = Math.Max(0, i - 2);
            int lastContextVertex = Math.Min(route.Count - 1, i + 1);
            LineString routeContext = new(Enumerable.Range(firstContextVertex, lastContextVertex - firstContextVertex + 1)
                .Select(index => route[index]).ToArray());
            if (evaluator.Evaluate(route[i - 1], route[i], routeContext) is not { } edge)
            {
                if (trial)
                {
                    return null;
                }
                throw new PlanningException("Маршрут не прошёл проверку препятствий.");
            }
            length += edge.Length;
            forest += Math.Min(edge.Length, edge.Forest + edge.OpenCanopyForest + edge.DenseForest);
            denseForest += edge.DenseForest;
            field += edge.Field;
            cost += edge.Cost(profile);
            crossings.UnionWith(edge.Crossings);
            bridgeCandidates.UnionWith(edge.BridgeCandidates);
            gasCandidates.UnionWith(edge.GasCandidates);
            underpassCandidates.UnionWith(edge.UnderpassCandidates);
            foreach (RoadCrossingEvidence crossing in edge.RoadCrossingEvents.OrderBy(crossing => route[i - 1].Distance(crossing.Location)))
            {
                RoadCrossingEvent contact = new(crossing.RoadId, crossing.Kind, projection.Inverse(crossing.Location));
                double station = projectedOffset + route[i - 1].Distance(crossing.Location);
                (long, RoadCrossingKind) key = (crossing.RoadId, crossing.Kind);
                if (!lastContactStations.TryGetValue(key, out (double Station, int Segment) previous)
                    || previous.Segment == i || Math.Abs(station - previous.Station) > RoadContactStationToleranceMetres)
                {
                    roadCrossingEvents.Add(contact);
                }
                lastContactStations[key] = (station, i);
            }
            projectedOffset += route[i - 1].Distance(route[i]);
        }

        if (length > options.MaxRouteLengthMetres)
        {
            rejection = new(
                $"Маршрут длиной {length:F0} м превышает заданный максимум "
                + $"{options.MaxRouteLengthMetres:F0} м.",
                PlanningErrorReason.RouteLengthLimitExceeded)
            {
                ActualRouteLengthMetres = length,
                MaximumRouteLengthMetres = options.MaxRouteLengthMetres
            };
            return null;
        }

        // A nearby aerial candidate and a ground crossing are meaningful choices,
        // even when their lines occupy almost the same map corridor.
        if (result.Any(existing => existing != locallyDistinctFrom && (existing.GasPipelineCandidateIds ?? [])
            .SequenceEqual(gasCandidates.OrderBy(id => id))
            && (existing.UnderpassCandidateIds ?? []).SequenceEqual(underpassCandidates.OrderBy(id => id))
            && Similar(existing.Geometry, route, projection, options.CellSizeMetres)))
        {
            return null;
        }

        RouteAlternative alternative =
            new(
                Guid.NewGuid(),
                evaluator.ConceptualCrossings.Count == 0 ? profile.Name : "Вариант · Воздушный переход",
                Array.AsReadOnly(route.Select(projection.Inverse).ToArray()),
                new(
                    length,
                    forest,
                    field,
                    roadCrossingEvents.Count,
                    crossings.Count,
                    bridgeCandidates.Count,
                    cost,
                    null,
                    gasCandidates.Count,
                    terrain.RailwayCrossings.Count(route, ct),
                    roadCrossingEvents.Count(crossing => crossing.Kind == RoadCrossingKind.DirectDirt),
                    roadCrossingEvents.Count(crossing => crossing.Kind == RoadCrossingKind.DirectSand),
                    roadCrossingEvents.Count(crossing => crossing.Kind == RoadCrossingKind.ConceptualOverhead))
                { DenseForestMetres = denseForest },
                Array.AsReadOnly(postProcessor.BridgeTransitionPoints(route)
                    .Select(projection.Inverse).ToArray()),
                terrain.RoadContacts.Analyze(route, ct),
                Array.AsReadOnly(gasCandidates.OrderBy(id => id).ToArray()),
                Array.AsReadOnly(underpassCandidates.OrderBy(id => id).ToArray()),
                Array.AsReadOnly(roadCrossingEvents.ToArray()),
                terrain.UnderpassCrossings.Passages(route, underpassCandidates, projection),
                evaluator.ConceptualCrossings);
        alternative.ValidateConceptualCrossings();
        ct.ThrowIfCancellationRequested();
        return alternative;
    }

    /// <summary>Returns stable alternatives, or the most specific diagnostic with every profile failure attached.</summary>
    public ReadOnlyCollection<RouteAlternative> Complete()
    {
        if (result.Count == 0)
        {
            // Prefer proof of a valid over-limit route, then a specific graph
            // connection diagnostic, then the first exhausted-search diagnostic.
            // Stable profile order breaks ties; retain every failure for consumers.
            PlanningException selected = failures.Select(failure => failure.Error)
                .OrderBy(error => error.Reason switch
                {
                    PlanningErrorReason.RouteLengthLimitExceeded => 0,
                    PlanningErrorReason.GridConnectionUnavailable => 1,
                    _ => 2
                })
                .ThenBy(error => error.ActualRouteLengthMetres ?? double.PositiveInfinity)
                .First();
            throw new PlanningException(selected.Message, selected.Reason, selected.TerrainKind, selected)
            {
                ActualRouteLengthMetres = selected.ActualRouteLengthMetres,
                MaximumRouteLengthMetres = selected.MaximumRouteLengthMetres,
                SearchFailures = failures.AsReadOnly(),
                SearchWasIncomplete = failures.Any(failure => failure.Error.SearchWasIncomplete)
            };
        }

        if (options.PreferOverheadGasCrossings)
        {
            // Consumers select the first alternative. Keep the shortest ground route
            // available, but initially show a mapped gas crossing when one was found.
            result = result.OrderByDescending(route => route.Metrics.PotentialGasPipelineCrossings > 0).ToList();
        }

        return result.AsReadOnly();
    }

    internal static bool Similar(
        IReadOnlyList<GeoCoordinate> existing,
        IReadOnlyList<Coordinate> candidate,
        LocalProjection projection,
        double cellSize)
    {
        // A sub-cell deviation is usually not a meaningful alternative corridor. Compare metres,
        // not exact floating-point equality of vertices. 90% overlap suppresses near-duplicates.
        var reference = new LineString(existing.Select(projection.Forward).ToArray());
        var proposed = new LineString(candidate.ToArray());
        Geometry corridor = reference.Buffer(cellSize * 0.75);
        if (proposed.Length == 0)
        {
            return true;
        }

        return proposed.Intersection(corridor).Length / proposed.Length
            >= AlternativeRoutePolicy.MaximumCorridorOverlap;
    }

}
