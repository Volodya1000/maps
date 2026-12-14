using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>
/// Automatic second search after ordinary routing is exhausted. A provisional
/// graph may move a road contact. The final proposal must witness the actual
/// contact, then pass the standard route builder with exploration disabled.
/// </summary>
internal static class ProjectAlternativeSearch
{
    public static IReadOnlyList<RouteAlternative>? Create(IReadOnlyList<GeoCoordinate> points,
        PreparedRoutingArea area, GeoBounds bounds, RoutingOptions options, IGridGenerator generator,
        IGridPathfinder pathfinder, CancellationToken ct)
    {
        IReadOnlyList<RouteAlternative>? original = EnclosedRoadProposal.TryCreate(points, area, options, pathfinder, ct);
        if (points.Count != 2 || !area.Terrain.HasRoads)
        {
            return original;
        }

        PreparedTerrainData terrain = area.Terrain;
        List<RouteAlternative> results = original?.Select(route => Compare(route, ProjectGoal.Baseline)).ToList() ?? [];
        RouteAlternative? baseline = results.FirstOrDefault();
        bool canReduceForest = baseline is null || baseline.Metrics.ForestMetres > 0;
        bool canReduceBuiltUp = baseline is null || baseline.ProjectComparison!.BuiltUpMetres > 0;
        // A proposal must include at least one verified road crossing.
        if (!canReduceForest && !canReduceBuiltUp && baseline?.Metrics.RoadCrossings == 1)
        {
            return results.AsReadOnly();
        }

        // Reuse the expanded data, but spend the mesh budget on the initial search window.
        GridMesh mesh = generator.Generate(bounds, options, area.Projection);
        Coordinate limit = area.Projection.Forward(new GeoCoordinate(bounds.North, bounds.East));
        Envelope window = new(mesh.Minimum, limit);
        mesh = mesh with
        {
            Portals = terrain.TransitionPortals.Concat(options.AllowExperimentalPedestrianUnderpasses
                ? terrain.UnderpassCrossings.Portals : []).Where(portal => portal.Coordinates.All(p => window.Covers(p))).ToArray()
        };

        TerrainEvaluator exploratory = new(terrain, allowUnderpasses: options.AllowExperimentalPedestrianUnderpasses,
            exploreOverhead: true, measureBuiltUp: canReduceBuiltUp);
        RouteGeometryBuilder search = new(pathfinder, mesh, exploratory, area.Projection, new(exploratory, terrain, window));
        double cap = Math.Min(options.MaxRouteLengthMetres,
            points[0].DistanceTo(points[1]) * ProjectDetourPolicy.MaximumLengthFactor);
        if (canReduceForest)
        {
            TryProfile(ProjectDetourPolicy.Forest, ProjectGoal.LessForest);
        }
        if (canReduceBuiltUp)
        {
            TryProfile(ProjectDetourPolicy.BuiltUp, ProjectGoal.LessBuiltUp);
        }
        if (results.All(route => route.Metrics.RoadCrossings > 1))
        {
            TryProfile(ProjectDetourPolicy.Crossings, ProjectGoal.FewerCrossings);
        }
        ct.ThrowIfCancellationRequested();
        return results.Count == 0 ? null : results.AsReadOnly();

        void TryProfile(CostProfile profile, ProjectGoal goal)
        {
            ct.ThrowIfCancellationRequested();
            List<Coordinate> path;
            try
            {
                path = search.Build(points, profile, ct);
            }
            catch (PlanningException error) when (!error.SearchWasIncomplete && error.Reason is
                PlanningErrorReason.NoRouteInSearchArea or PlanningErrorReason.GridConnectionUnavailable)
            {
                return;
            }

            if (results.Any(existing => RouteAlternativeBuilder.Similar(existing.Geometry, path,
                    area.Projection, mesh.CellSizeMetres)))
            {
                return;
            }
            RouteAlternative? proposal = Verify(path, terrain, window, options, profile, ct);
            if (proposal is null || proposal.Metrics.LengthMetres > cap)
            {
                return;
            }
            proposal = Compare(proposal, goal);
            if (baseline is { } reference
                && (proposal.Metrics.RoadCrossings > reference.Metrics.RoadCrossings
                    || (profile == ProjectDetourPolicy.Forest && proposal.Metrics.ForestMetres >= reference.Metrics.ForestMetres)
                    || (profile == ProjectDetourPolicy.BuiltUp && proposal.ProjectComparison!.BuiltUpMetres >= reference.ProjectComparison!.BuiltUpMetres)))
            {
                return;
            }
            if (profile == ProjectDetourPolicy.Crossings
                && results.Any(existing => existing.Metrics.RoadCrossings <= proposal.Metrics.RoadCrossings))
            {
                return;
            }
            results.Add(proposal with { Name = proposal.Name + " · " + profile.Name });
        }

        RouteAlternative Compare(RouteAlternative route, ProjectGoal goal)
        {
            Coordinate[] line = route.Geometry.Select(area.Projection.Forward).ToArray();
            double measured = 0;
            for (int i = 1; i < line.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                double projected = line[i - 1].Distance(line[i]);
                if (projected > 0)
                {
                    double fraction = BuildingExposure.Measure(terrain, line[i - 1], line[i]) / projected;
                    measured += fraction * route.Geometry[i - 1].DistanceTo(route.Geometry[i]);
                }
            }
            return route with { ProjectComparison = new(goal, Math.Min(route.Metrics.LengthMetres, measured)) };
        }
    }

    private static RouteAlternative? Verify(List<Coordinate> path, PreparedTerrainData terrain, Envelope window,
        RoutingOptions options, CostProfile profile, CancellationToken ct)
    {
        List<EnclosedRoadProposal> contacts = [];
        for (int i = 1; i < path.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            LineString segment = new([path[i - 1], path[i]]);
            if (!window.Covers(segment.EnvelopeInternal) || terrain.Index.Query(segment.EnvelopeInternal)
                .Any(obstacle => obstacle.Kind == TerrainKind.ApprovedCrossing && obstacle.Geometry.Intersects(segment)))
            {
                return null;
            }
            GeoCoordinate[] endpoints = [terrain.Projection.Inverse(path[i - 1]), terrain.Projection.Inverse(path[i])];
            EnclosedRoadProposal.AddFallbackContacts(endpoints, terrain, segment, options, contacts, ct);
        }

        if (contacts.Count == 0 || contacts.Select(c => (c.Crossing.Witness.RoadId, c.Crossing.Location))
            .Distinct().Count() != contacts.Count)
        {
            return null;
        }
        TerrainEvaluator strict = new(terrain, allowUnderpasses: options.AllowExperimentalPedestrianUnderpasses,
            conceptualProposals: contacts, measureBuiltUp: profile.BuiltUp > 0);
        RouteAlternativeBuilder builder = new(strict, new(strict, terrain, window), terrain, options);
        try
        {
            // The builder checks each edge with adjacent vertices. A provisional
            // contact can turn out to be a touch in the full route context.
            if (builder.Add(path, profile, ct) is not null)
            {
                return null;
            }
        }
        catch (PlanningException error) when (!error.SearchWasIncomplete)
        {
            // Discard only this trial. Previously verified alternatives remain usable.
            return null;
        }
        return builder.Complete().Single();
    }
}
