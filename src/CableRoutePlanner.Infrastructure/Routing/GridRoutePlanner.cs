using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Coordinates package-bounded preparation, grid generation and ordered engineering cost profiles.</summary>
/// <remarks>
/// The planner owns one reusable prepared area. Search graphs, measured edge caches
/// and result builders belong to each calculation, including concurrent requests.
/// Geometry operations and alternative metrics have separate internal owners.
/// </remarks>
public sealed class GridRoutePlanner(
    IGeodataRepository data,
    IGridGenerator gridGenerator,
    IGridPathfinder pathfinder,
    ILogger<GridRoutePlanner> logger,
    IElevationProvider? elevation = null) : IRoutePlanner
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct SearchMargins(double LatitudeDegrees, double LongitudeDegrees);
    private sealed record SearchAttempt(RoutingOptions Options, int Number, bool SurfaceRecovery);

    private const double MinimumSearchMarginMetres = 1_000;
    private const double MaximumSearchMarginMetres = 5_000;
    private const int MaximumSearchAreaExpansions = 2;

    private readonly PreparedRoutingAreaCache _areas = new(data);

    /// <summary>Builds permitted, distinct alternatives through the points in their supplied order.</summary>
    /// <param name="points">Geographic waypoints inside the package coverage.</param>
    /// <param name="options">Validated grid/resource settings and inclusive route-length limit.</param>
    /// <param name="cancellationToken">Cancels preparation or search without publishing partial results.</param>
    /// <returns>Read-only alternatives in profile order, stably prioritizing mapped gas crossings.</returns>
    /// <exception cref="PlanningException">Input, resource limits or every profile prevent a usable route.</exception>
    /// <exception cref="OperationCanceledException">The calculation was cancelled.</exception>
    public async Task<IReadOnlyList<RouteAlternative>> PlanAsync(
        IReadOnlyList<GeoCoordinate> points,
        RoutingOptions options,
        CancellationToken cancellationToken)
    {
        options.Validate();
        if (points.Count < 2)
        {
            throw new PlanningException("Установите минимум две точки.");
        }

        if (points.Any(p => !data.Info.Contains(p)))
        {
            throw new PlanningException(
                "Для выбранной точки нет данных в офлайн-пакете.", PlanningErrorReason.PointOutsidePackage);
        }

        cancellationToken.ThrowIfCancellationRequested();
        GeoBounds initialBounds = SearchBounds(points, 0);
        PreparedRoutingArea first = await _areas.GetAsync(initialBounds, cancellationToken);
        bool unavoidable = DenseForestEnclosure.RequiresCrossing(points, first.Terrain, cancellationToken);
        if (!unavoidable)
        {
            try
            {
                return await SearchAsync(points, options, first, allowDenseForest: false, cancellationToken);
            }
            catch (PlanningException error) when (first.Terrain.HasDenseForest
                && !error.SearchWasIncomplete && error.Reason is PlanningErrorReason.NoRouteInSearchArea
                    or PlanningErrorReason.GridConnectionUnavailable or PlanningErrorReason.RouteLengthLimitExceeded)
            {
                // Retry only an exhausted search. Cancellation, invalid inputs and resource limits propagate.
            }
        }

        return await SearchAsync(points, options, first, allowDenseForest: true, cancellationToken);
    }

    private GeoBounds SearchBounds(IReadOnlyList<GeoCoordinate> points, int expansion)
    {
        SearchMargins margins = SearchMarginDegrees(points, expansion);
        GeoBounds coverage = data.Info.Bounds;
        return new(
            Math.Max(points.Min(point => point.Longitude) - margins.LongitudeDegrees, coverage.West),
            Math.Max(points.Min(point => point.Latitude) - margins.LatitudeDegrees, coverage.South),
            Math.Min(points.Max(point => point.Longitude) + margins.LongitudeDegrees, coverage.East),
            Math.Min(points.Max(point => point.Latitude) + margins.LatitudeDegrees, coverage.North));
    }

    private async Task<IReadOnlyList<RouteAlternative>> SearchAsync(IReadOnlyList<GeoCoordinate> points,
        RoutingOptions options, PreparedRoutingArea first, bool allowDenseForest, CancellationToken cancellationToken)
    {
        Guid calculationId = Guid.NewGuid();
        Stopwatch calculationTimer = Stopwatch.StartNew();
        RoutingOptions refined = options with { CellSizeMetres = RoutingOptions.MinCellSizeMetres };
        GeoBounds? previousBounds = null;
        PlanningException? failure = null;
        int attempt = 0;
        PreparedRoutingArea? lastArea = null;
        bool incompleteSearch = false;
        for (int expansion = 0; expansion <= MaximumSearchAreaExpansions; expansion++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GeoBounds bounds = expansion == 0 ? first.Bounds : SearchBounds(points, expansion);
            if (previousBounds == bounds)
            {
                break;
            }
            previousBounds = bounds;
            PreparedRoutingArea area = expansion == 0 ? first : await _areas.GetAsync(bounds, cancellationToken);
            if (allowDenseForest)
            {
                area = area with { Terrain = area.Terrain with { AllowDenseForest = true } };
            }
            lastArea = area;
            RoutingLog.PreparationLog(logger, area.QueryMilliseconds, area.PreparationMilliseconds);
            (RoutingOptions Options, bool Surface)[] strategies = expansion == 0
                ? [(options, false), (refined, true)] : [(refined, true)];
            foreach ((RoutingOptions settings, bool surface) in strategies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int currentAttempt = attempt++;
                SearchAttempt search = new(settings, currentAttempt, surface);
                try
                {
                    IReadOnlyList<RouteAlternative> routes = await Task.Run<IReadOnlyList<RouteAlternative>>(
                        () => CalculateAsync(points, bounds, area, search, calculationId, cancellationToken), cancellationToken);
                    RoutingLog.RoutesCompletedLog(logger, routes.Count, points.Count, calculationTimer.ElapsedMilliseconds);
                    return routes;
                }
                catch (PlanningException error) when (error.Reason is
                    PlanningErrorReason.GridConnectionUnavailable or PlanningErrorReason.NoRouteInSearchArea
                    or PlanningErrorReason.RouteLengthLimitExceeded)
                {
                    if (failure?.Reason != PlanningErrorReason.RouteLengthLimitExceeded
                        || error.Reason == PlanningErrorReason.RouteLengthLimitExceeded
                            && (error.ActualRouteLengthMetres ?? double.PositiveInfinity)
                                < (failure.ActualRouteLengthMetres ?? double.PositiveInfinity))
                    {
                        failure = error;
                    }
                    incompleteSearch |= error.SearchWasIncomplete;
                }
            }
        }
        // Ordinary routes have priority; proposals grant only their own road contacts after ordinary attempts.
        if (!incompleteSearch && lastArea is not null && failure?.Reason is PlanningErrorReason.NoRouteInSearchArea
            or PlanningErrorReason.GridConnectionUnavailable or PlanningErrorReason.RouteLengthLimitExceeded)
        {
            IReadOnlyList<RouteAlternative>? proposal = await Task.Run(
                () => ProjectAlternativeSearch.Create(points, lastArea, first.Bounds, options, gridGenerator, pathfinder, cancellationToken),
                cancellationToken);
            if (proposal is not null)
            {
                return proposal;
            }
        }
        if (incompleteSearch && failure is { SearchWasIncomplete: false })
        {
            throw new PlanningException(failure.Message, failure.Reason, failure.TerrainKind, failure)
            {
                SearchWasIncomplete = true,
                SearchFailures = failure.SearchFailures,
                ActualRouteLengthMetres = failure.ActualRouteLengthMetres,
                MaximumRouteLengthMetres = failure.MaximumRouteLengthMetres
            };
        }
        throw failure!;
    }

    /// <summary>Converts a bounded detour allowance in metres to separate latitude/longitude margins.</summary>
    /// <remarks>
    /// Ten percent of the longest consecutive leg is clamped to 1–5 km. The
    /// longitude correction uses the mean latitude's cosine and caps at 180 degrees
    /// near the poles. This bounds loaded data; it does not guarantee search completeness.
    /// </remarks>
    private static SearchMargins SearchMarginDegrees(IReadOnlyList<GeoCoordinate> points, int expansion = 0)
    {
        double spanMetres = points
            .Zip(points.Skip(1), (from, to) => from.DistanceTo(to))
            .DefaultIfEmpty()
            .Max();
        double marginMetres = Math.Clamp(
            Math.Max(MinimumSearchMarginMetres, spanMetres * 0.1),
            MinimumSearchMarginMetres,
            MaximumSearchMarginMetres);
        marginMetres = Math.Min(MaximumSearchMarginMetres, marginMetres * (1 << expansion));
        double latitude = points.Average(point => point.Latitude);
        double latitudeDegrees = marginMetres / (GeoCoordinate.MeanEarthRadiusMetres * Math.PI / 180);
        double longitudeScale = Math.Abs(Math.Cos(latitude * Math.PI / 180));
        double longitudeDegrees = longitudeScale > double.Epsilon
            ? Math.Min(180, latitudeDegrees / longitudeScale)
            : 180;
        return new(latitudeDegrees, longitudeDegrees);
    }

    private async Task<IReadOnlyList<RouteAlternative>> CalculateAsync(
        IReadOnlyList<GeoCoordinate> points,
        GeoBounds bounds,
        PreparedRoutingArea area,
        SearchAttempt attempt,
        Guid calculationId,
        CancellationToken ct)
    {
        RoutingOptions options = attempt.Options;
        LocalProjection projection = area.Projection;
        TerrainEvaluator evaluator = new(area.Terrain, preferGas: options.PreferOverheadGasCrossings, allowUnderpasses: options.AllowExperimentalPedestrianUnderpasses);
        Coordinate maximum = projection.Forward(new GeoCoordinate(bounds.North, bounds.East));
        Envelope window = new(projection.Forward(new GeoCoordinate(bounds.South, bounds.West)), maximum);
        RouteGeometryPostProcessor postProcessor = new(evaluator, area.Terrain, window);
        GridMesh mesh = gridGenerator.Generate(bounds, options, projection);
        mesh = mesh with
        {
            // A portal outside the queried area could bypass obstacles we never loaded.
            Portals = area.Terrain.TransitionPortals.Concat(options.AllowExperimentalPedestrianUnderpasses
                ? area.Terrain.UnderpassCrossings.Portals : []).Where(portal => portal.Coordinates.All(point =>
                point.X >= mesh.Minimum.X && point.Y >= mesh.Minimum.Y
                && point.X <= maximum.X && point.Y <= maximum.Y)).ToArray()
        };
        RoutingLog.SearchMeshLog(logger, calculationId, options.CellSizeMetres, mesh.CellSizeMetres,
            mesh.Nodes.Length, mesh.Columns, mesh.Rows, bounds.West, bounds.South, bounds.East, bounds.North,
            mesh.Portals.Count, attempt.Number);
        RoutingLog.SearchAttemptLog(logger, calculationId, attempt.Number, GridSearchGraph.ConnectionRadiusCells, attempt.SurfaceRecovery);
        SurfaceDetourSearch? surface = attempt.SurfaceRecovery
            ? SurfaceDetourSearch.ForRoute(evaluator, new Envelope(mesh.Minimum, maximum), options.MaxNodes,
                points.Select(projection.Forward), ct) : null;
        RouteGeometryBuilder geometryBuilder = new(pathfinder, mesh, evaluator, projection, postProcessor,
            logger, calculationId, surface);

        RouteAlternativeBuilder alternatives = new(evaluator, postProcessor, area.Terrain, options);
        foreach (CostProfile profile in CostProfile.Defaults)
        {
            ct.ThrowIfCancellationRequested();
            profile.Validate();
            List<Coordinate> route;
            try
            {
                route = geometryBuilder.Build(points, profile, ct);
            }
            catch (PlanningException error) when (error.Reason is
                PlanningErrorReason.GridConnectionUnavailable or PlanningErrorReason.NoRouteInSearchArea)
            {
                // Try other profiles, retaining the actual diagnostic even if no
                // earlier profile succeeded. Unexpected exceptions still propagate.
                alternatives.RecordFailure(profile, error);
                RoutingLog.ProfileUnavailableLog(logger, profile.Name, error.Reason, error);
                continue;
            }

            PlanningException? rejection = alternatives.Add(route, profile, ct);
            if (rejection is not null)
            {
                alternatives.RecordFailure(profile, rejection);
                RoutingLog.ProfileUnavailableLog(logger, profile.Name, rejection.Reason, rejection);
            }
        }

        IReadOnlyList<RouteAlternative> result = alternatives.Complete();
        if (points.Count == 2 && elevation?.Source is { } source)
        {
            result = await ElevationDetourSearch.AppendAsync(result, projection, window, alternatives,
                elevation, source, ct).ConfigureAwait(false);
        }
        RoutingLog.SearchCompletedLog(logger, result.Count, mesh.Nodes.Length, geometryBuilder.Edges.EvaluationCount);
        return result;
    }
}
