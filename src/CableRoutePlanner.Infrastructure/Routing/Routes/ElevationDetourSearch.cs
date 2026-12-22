using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Elevation;
using CableRoutePlanner.Infrastructure.Geography;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Probe a bounded fan around the endpoint chord without another grid search.</summary>
internal static class ElevationDetourSearch
{
    internal const int MaximumStationsPerPath = 128;
    private const int OffsetBands = 3;
    private const double MaximumOffsetMetres = 100;
    private const double MaximumOffsetFraction = 0.25;

    public static async Task<IReadOnlyList<RouteAlternative>> AppendAsync(
        IReadOnlyList<RouteAlternative> routes, LocalProjection projection, Envelope window,
        RouteAlternativeBuilder builder, IElevationProvider provider,
        ElevationSource source, IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
    {
        RouteAlternative baseline = routes.MinBy(route => route.Metrics.LengthMetres)!;
        if (!baseline.IsElevationCableLengthApplicable())
        {
            return routes;
        }
        if (points.Count > 2 || baseline.Metrics.LengthMetres > LocalElevationSearch.SectionLengthMetres)
        {
            LocalElevationSearch search = new(projection, window, builder, new(provider), source);
            return await search.AppendAsync(routes, baseline, points, ct).ConfigureAwait(false);
        }
        if (RouteElevationAnalyzer.BuildStations(baseline.Geometry, source.ResolutionMetres, ct,
                MaximumStationsPerPath) is not { } original)
        {
            return routes;
        }

        Coordinate start = projection.Forward(baseline.Geometry[0]);
        Coordinate finish = projection.Forward(baseline.Geometry[^1]);
        List<Coordinate[]> trials = [];
        List<List<(GeoCoordinate Coordinate, double DistanceMetres)>> paths = [original];
        foreach (Coordinate[] trial in Candidates(start, finish, window, source.ResolutionMetres))
        {
            ct.ThrowIfCancellationRequested();
            GeoCoordinate[] geometry = trial.Select(projection.Inverse).ToArray();
            if (RouteElevationAnalyzer.BuildStations(geometry, source.ResolutionMetres, ct,
                MaximumStationsPerPath) is { } stations
                && stations[^1].DistanceMetres <= original[^1].DistanceMetres * ElevationDetourPolicy.MaximumLengthFactor)
            {
                paths.Add(stations);
                trials.Add(trial);
            }
        }
        if (trials.Count == 0)
        {
            return routes;
        }

        RouteElevationAnalyzer analyzer = new(provider);
        RouteElevationSample[][] samples = await analyzer.ReadSamplesAsync(paths, source, ct).ConfigureAwait(false);
        List<RouteAlternative> result = routes.ToList();
        RouteAlternative measured = baseline.WithElevationSamples(source, samples[0], original[^1].DistanceMetres);
        result[result.IndexOf(baseline)] = measured;
        RouteElevationProfile reference = measured.ElevationProfile!;
        if (reference.HasCompleteCoverage)
        {
            IEnumerable<(Coordinate[] Path, RouteElevationProfile Profile)> ranked = trials
                .Zip(samples.Skip(1), (path, stations) => (Path: path, Profile: RouteElevationProfile.Create(
                    source, stations, stations[^1].DistanceMetres, isCableLengthApplicable: true)))
                .Where(candidate => ElevationDetourPolicy.Improves(reference, candidate.Profile))
                .OrderBy(candidate => ElevationDetourPolicy.Variation(candidate.Profile))
                .ThenBy(candidate => candidate.Profile.HorizontalLengthMetres);
            foreach ((Coordinate[] path, RouteElevationProfile profile) in ranked)
            {
                ct.ThrowIfCancellationRequested();
                RouteAlternative? candidate = builder.Measure(path, ElevationDetourPolicy.Profile, ct, out _, trial: true);
                if (candidate is not null && ElevationDetourPolicy.AllowsDetour(baseline, candidate))
                {
                    result.Add(candidate.WithElevationSamples(source, profile.Samples, profile.HorizontalLengthMetres));
                    break;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }

    internal static IEnumerable<Coordinate[]> Candidates(Coordinate start, Coordinate end, Envelope window,
        double resolutionMetres, bool compact = false)
    {
        double length = start.Distance(end);
        double limit = Math.Min(MaximumOffsetMetres, length * MaximumOffsetFraction);
        double step = Math.Max(resolutionMetres, limit / OffsetBands);
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        for (int band = 1; band <= OffsetBands && band * step <= limit; band++)
        {
            foreach (double offset in new[] { band * step, -band * step })
            {
                Coordinate At(double fraction) => new(start.X + dx * fraction - dy * offset / length,
                    start.Y + dy * fraction + dx * offset / length);

                Coordinate[][] shapes =
                [
                    [start, At(0.5), end],
                    [start, At(0.25), At(0.75), end],
                    [start, At(0.3), end],
                    [start, At(0.7), end],
                    [start, At(0.15), At(0.5), end],
                    [start, At(0.5), At(0.85), end]
                ];
                foreach (Coordinate[] path in compact ? shapes.Take(2) : shapes)
                {
                    if (path.All(point => window.Covers(point)))
                    {
                        yield return path;
                    }
                }
            }
        }
    }
}
