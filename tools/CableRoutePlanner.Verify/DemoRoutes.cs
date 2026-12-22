using System.Globalization;
using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Verify;

internal static class DemoRoutes
{
    private const double MinimumDetourFactor = 1.10;
    private const double MaximumDirectFactor = 1.01;
    private sealed record Example(string Name, GeoCoordinate[] Points, double CellSizeMetres, bool Underpasses, string Expected);

    public static async Task<int> RunAsync(IGeodataRepository repository, IPlanningSession session, string catalog)
    {
        DataPackageInfo map = repository.Info;
        if (map.RegionId != "belarus" || !map.HasCanopySamples)
        {
            Console.Error.WriteLine($"RegionId={map.RegionId}, HasCanopySamples={map.HasCanopySamples}. Требуется карта Беларуси с покрытием крон.");
            return 1;
        }

        using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(catalog));
        Example[] cases = document.RootElement.EnumerateArray().Select(ReadExample).ToArray();
        if (cases is not { Length: > 0 })
        {
            Console.Error.WriteLine($"В каталоге {catalog} нет маршрутов.");
            return 1;
        }
        HashSet<string> names = new(StringComparer.Ordinal);
        int failures = 0;
        foreach (Example example in cases)
        {
            if (string.IsNullOrWhiteSpace(example.Name) || !names.Add(example.Name)
                || example.Points is not { Length: >= 2 and <= PlanningSession.MaximumWaypointCount })
            {
                Console.Error.WriteLine($"Name={example.Name}, Points={example.Points?.Length}. Требуются уникальное имя и от 2 до {PlanningSession.MaximumWaypointCount} точек.");
                return 1;
            }
            session.Clear();
            Console.WriteLine(example.Name);
            try
            {
                using CancellationTokenSource limit = new(TimeSpan.FromMinutes(2));
                foreach (GeoCoordinate point in example.Points)
                {
                    await session.AddAsync(point, limit.Token);
                }
                RoutingOptions options = new(CellSizeMetres: example.CellSizeMetres,
                    AllowExperimentalPedestrianUnderpasses: example.Underpasses);
                IReadOnlyList<RouteAlternative> routes = await session.BuildAsync(options, limit.Token);
                foreach (RouteAlternative route in routes)
                {
                    RouteMetrics m = route.Metrics;
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {route.Name} · {m.LengthMetres:F1} м · густой лес {m.DenseForestMetres:F1} м · ↑{m.AscentMetres:F1} ↓{route.ElevationProfile?.DescentMetres:F1}"));
                }
                if (Matches(routes, example.Expected))
                {
                    continue;
                }
                Console.Error.WriteLine($"Не воспроизведён сценарий {example.Expected}.");
            }
            catch (Exception error) when (error is PlanningException or OperationCanceledException)
            {
                Console.Error.WriteLine(error.Message);
            }
            failures++;
        }
        Console.WriteLine($"Пройдено {cases.Length - failures}/{cases.Length}");
        return failures == 0 ? 0 : 1;
    }

    private static Example ReadExample(JsonElement item)
    {
        GeoCoordinate[] points = item.GetProperty("points").EnumerateArray()
            .Select(p => new GeoCoordinate(p.GetProperty("lat").GetDouble(), p.GetProperty("lon").GetDouble()))
            .ToArray();
        return new(item.GetProperty("name").GetString() ?? string.Empty, points,
            item.GetProperty("cellSizeMetres").GetDouble(), item.GetProperty("underpasses").GetBoolean(),
            item.GetProperty("expected").GetString() ?? string.Empty);
    }

    private static bool Matches(IReadOnlyList<RouteAlternative> routes, string expected)
    {
        if (routes.Count == 0 || routes[0].ElevationProfile is not { HasCompleteCoverage: true })
        {
            return false;
        }
        RouteAlternative first = routes[0];
        RouteMetrics metrics = first.Metrics;
        double chord = first.Geometry[0].DistanceTo(first.Geometry[^1]);
        return expected switch
        {
            "relief" => routes.Any(r => r.Name == ElevationDetourPolicy.Profile.Name
                && r.ElevationProfile is { HasCompleteCoverage: true } profile
                && ElevationDetourPolicy.Variation(profile) < ElevationDetourPolicy.Variation(first.ElevationProfile!)),
            "dense" => metrics.DenseForestMetres > 0 && routes.Any(r => r.Metrics.DenseForestMetres < metrics.DenseForestMetres),
            "detour" => metrics.ForestMetres > 0 && metrics.DenseForestMetres == 0 && metrics.LengthMetres > chord * MinimumDetourFactor,
            "direct" => metrics.ForestMetres > 0 && metrics.DenseForestMetres == 0 && metrics.LengthMetres <= chord * MaximumDirectFactor,
            "bridge" => metrics.PotentialBridgeCrossings > 0,
            "gas" => metrics.PotentialGasPipelineCrossings > 0,
            "rail" => metrics.RailwayCrossings > 0,
            "air" => first.IsConceptual && metrics.ProposedOverheadCrossings > 0,
            "underpass" => first.UnderpassPassages is { Count: > 0 },
            _ => false
        };
    }
}
