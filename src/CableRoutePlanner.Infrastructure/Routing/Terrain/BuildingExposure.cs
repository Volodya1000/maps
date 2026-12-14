using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>
/// Local exposure proxy, independent of administrative boundaries. Sweep the intervals
/// inside circles around building envelope centres. Multiple buildings count as a
/// cluster, never as repeated charges for the same metre.
/// </summary>
internal static class BuildingExposure
{
    public static double Measure(PreparedTerrainData terrain, Coordinate start, Coordinate end)
    {
        const double radius = ProjectDetourPolicy.BuildingRadiusMetres;
        double length = start.Distance(end);
        if (length == 0)
        {
            return 0;
        }

        Envelope area = new(start, end);
        area.ExpandBy(radius);
        List<(double Station, int Delta)> events = [];
        double dx = (end.X - start.X) / length;
        double dy = (end.Y - start.Y) / length;
        foreach (TerrainObstacle obstacle in terrain.Index.Query(area))
        {
            if (obstacle.Kind != TerrainKind.Building)
            {
                continue;
            }
            Coordinate centre = obstacle.Geometry.EnvelopeInternal.Centre;
            double x = centre.X - start.X;
            double y = centre.Y - start.Y;
            double normal = x * dy - y * dx;
            if (Math.Abs(normal) >= radius)
            {
                continue;
            }
            double along = x * dx + y * dy;
            double half = Math.Sqrt(radius * radius - normal * normal);
            double entry = Math.Max(0, along - half);
            double exit = Math.Min(length, along + half);
            if (entry < exit)
            {
                events.Add((entry, 1));
                events.Add((exit, -1));
            }
        }

        events.Sort();
        int count = 0;
        double previous = 0;
        double covered = 0;
        foreach ((double station, int delta) in events)
        {
            if (count >= ProjectDetourPolicy.MinimumBuildings)
            {
                covered += station - previous;
            }
            count += delta;
            previous = station;
        }
        return covered;
    }
}
