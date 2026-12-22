using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Elevation;
using CableRoutePlanner.Infrastructure.Geography;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Spend a fixed trial budget on the most uneven stretches between mandatory waypoints.</summary>
internal sealed class LocalElevationSearch(LocalProjection projection, Envelope window,
    RouteAlternativeBuilder builder, RouteElevationAnalyzer analyzer, ElevationSource source)
{
    internal const double SectionLengthMetres = 600;
    private const int MaximumSections = 6;
    private const int MaximumChecksPerSection = 4;

    private sealed record Section(int First, int Last, RouteElevationProfile Profile);
    private sealed record Trial(Section Section, Coordinate[] Path);

    public async Task<IReadOnlyList<RouteAlternative>> AppendAsync(IReadOnlyList<RouteAlternative> routes,
        RouteAlternative baseline, IReadOnlyList<GeoCoordinate> points, CancellationToken ct)
    {
        RouteAlternative measured = await analyzer.AnalyzeAsync(baseline, ct).ConfigureAwait(false);
        List<RouteAlternative> result = routes.ToList();
        result[result.IndexOf(baseline)] = measured;
        RouteElevationProfile reference = measured.ElevationProfile!;
        if (!reference.HasCompleteCoverage)
        {
            return result.AsReadOnly();
        }

        IReadOnlyList<RouteElevationSample> samples = reference.Samples;
        HashSet<GeoCoordinate> mandatory = points.Select(p => projection.Inverse(projection.Forward(p))).ToHashSet();
        if (!mandatory.IsSubsetOf(samples.Select(sample => sample.Coordinate)))
        {
            return result.AsReadOnly();
        }
        IEnumerable<Section> sections = Sections(samples, mandatory, ct)
            .OrderByDescending(section => ElevationDetourPolicy.Variation(section.Profile)).Take(MaximumSections);
        Dictionary<int, Trial> replacements = await SelectAsync(sections, ct).ConfigureAwait(false);
        if (replacements.Count > 0)
        {
            Coordinate[] path = Splice(samples, baseline.Geometry, replacements, ct);
            // Each splice passed the corridor test locally. A single improvement can occupy
            // less than ten percent of a long route. Still deduplicate against other profiles.
            RouteAlternative? candidate = builder.Measure(path, ElevationDetourPolicy.Profile, ct,
                out _, trial: true, locallyDistinctFrom: baseline);
            if (candidate is not null && ElevationDetourPolicy.AllowsDetour(baseline, candidate))
            {
                RouteAlternative final = await analyzer.AnalyzeAsync(candidate, ct).ConfigureAwait(false);
                if (ElevationDetourPolicy.Improves(reference, final.ElevationProfile!, combined: true))
                {
                    result.Add(final);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        return result.AsReadOnly();
    }

    private IEnumerable<Section> Sections(IReadOnlyList<RouteElevationSample> samples,
        HashSet<GeoCoordinate> mandatory, CancellationToken ct)
    {
        int first = 0;
        for (int last = 1; last < samples.Count; last++)
        {
            ct.ThrowIfCancellationRequested();
            double start = samples[first].DistanceMetres;
            double length = samples[last].DistanceMetres - start;
            if (last != samples.Count - 1 && !mandatory.Contains(samples[last].Coordinate)
                && samples[last + 1].DistanceMetres - start <= SectionLengthMetres)
            {
                continue;
            }
            List<RouteElevationSample> local = [];
            for (int i = first; i <= last; i++)
            {
                RouteElevationSample sample = samples[i];
                local.Add(new(sample.Coordinate, sample.DistanceMetres - start, sample.ElevationMetres, sample.GradePercent));
            }
            RouteElevationProfile profile = RouteElevationProfile.Create(source, local, length, isCableLengthApplicable: true);
            if (ElevationDetourPolicy.Variation(profile) >= ElevationDetourPolicy.MinimumSavingMetres)
            {
                yield return new(first, last, profile);
            }
            first = last;
        }
    }

    private async Task<Dictionary<int, Trial>> SelectAsync(IEnumerable<Section> sections, CancellationToken ct)
    {
        List<Trial> trials = [];
        List<List<(GeoCoordinate Coordinate, double DistanceMetres)>> paths = [];
        foreach (Section section in sections)
        {
            IReadOnlyList<RouteElevationSample> samples = section.Profile.Samples;
            Coordinate start = projection.Forward(samples[0].Coordinate);
            Coordinate end = projection.Forward(samples[^1].Coordinate);
            foreach (Coordinate[] path in ElevationDetourSearch.Candidates(start, end, window, source.ResolutionMetres, compact: true))
            {
                if (RouteElevationAnalyzer.BuildStations(path.Select(projection.Inverse).ToArray(),
                    source.ResolutionMetres, ct, ElevationDetourSearch.MaximumStationsPerPath) is { } stations)
                {
                    trials.Add(new(section, path));
                    paths.Add(stations);
                }
            }
        }

        Dictionary<int, Trial> selected = [];
        if (paths.Count == 0)
        {
            return selected;
        }
        RouteElevationSample[][] heights = await analyzer.ReadSamplesAsync(paths, source, ct).ConfigureAwait(false);
        IEnumerable<IGrouping<int, Trial>> groups = trials.Zip(heights, (trial, samples) =>
                (Trial: trial, Profile: RouteElevationProfile.Create(source, samples, samples[^1].DistanceMetres, true)))
            .Where(pair => ElevationDetourPolicy.Improves(pair.Trial.Section.Profile, pair.Profile))
            .OrderBy(pair => ElevationDetourPolicy.Variation(pair.Profile))
            .ThenBy(pair => pair.Profile.HorizontalLengthMetres)
            .GroupBy(pair => pair.Trial.Section.First, pair => pair.Trial);
        foreach (IGrouping<int, Trial> group in groups)
        {
            foreach (Trial trial in group.Take(MaximumChecksPerSection))
            {
                ct.ThrowIfCancellationRequested();
                RouteAlternative? route = builder.Measure(trial.Path, ElevationDetourPolicy.Profile, ct, out _, trial: true);
                if (route is not null && route.IsElevationCableLengthApplicable())
                {
                    selected.Add(group.Key, trial);
                    break;
                }
            }
        }
        return selected;
    }

    private Coordinate[] Splice(IReadOnlyList<RouteElevationSample> samples, IReadOnlyList<GeoCoordinate> geometry,
        Dictionary<int, Trial> replacements, CancellationToken ct)
    {
        HashSet<GeoCoordinate> vertices = geometry.ToHashSet();
        HashSet<int> ends = replacements.Values.Select(t => t.Section.Last).ToHashSet();
        List<Coordinate> path = [];
        int index = 0;
        while (index < samples.Count)
        {
            ct.ThrowIfCancellationRequested();
            if (replacements.TryGetValue(index, out Trial? trial))
            {
                path.AddRange(trial.Path.SkipLast(1));
                index = trial.Section.Last;
            }
            else
            {
                GeoCoordinate point = samples[index].Coordinate;
                if (vertices.Contains(point) || ends.Contains(index))
                {
                    path.Add(projection.Forward(point));
                }
                index++;
            }
        }
        return path.ToArray();
    }
}
