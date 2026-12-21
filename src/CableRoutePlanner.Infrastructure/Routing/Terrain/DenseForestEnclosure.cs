using CableRoutePlanner.Domain;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace CableRoutePlanner.Infrastructure.Routing;

internal static class DenseForestEnclosure
{
    // An interior ring is a closed boundary of dense canopy. Enlarging the
    // grid cannot connect points on opposite sides. A gap in the ring, in contrast,
    // is part of the exterior and must be left to the normal search.
    public static bool RequiresCrossing(IReadOnlyList<GeoCoordinate> points, PreparedTerrainData terrain, CancellationToken token)
    {
        if (!terrain.HasDenseForest)
        {
            return false;
        }

        Coordinate[] projected = points.Select(terrain.Projection.Forward).ToArray();
        for (int i = 0; i < projected.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Coordinate point = projected[i];
            foreach (TerrainObstacle obstacle in terrain.Index.Query(new Envelope(point)))
            {
                if (obstacle.Kind != TerrainKind.DenseForest)
                {
                    continue;
                }
                if (obstacle.PreparedGeometry.Contains(new Point(point)))
                {
                    return true;
                }
                foreach (Polygon polygon in PolygonExtracter.GetPolygons(obstacle.Geometry).Cast<Polygon>())
                {
                    if (polygon.EnvelopeInternal.Covers(point) && IsSeparated(polygon, point, projected, token))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool IsSeparated(Polygon polygon, Coordinate point, Coordinate[] projected, CancellationToken token)
    {
        for (int index = 0; index < polygon.NumInteriorRings; index++)
        {
            token.ThrowIfCancellationRequested();
            LineString ring = polygon.GetInteriorRingN(index);
            if (!ring.EnvelopeInternal.Covers(point))
            {
                continue;
            }
            Coordinate[] vertices = ring.Coordinates;
            if (PointLocation.LocateInRing(point, vertices) == Location.Interior
                && projected.Any(other => PointLocation.LocateInRing(other, vertices) == Location.Exterior))
            {
                return true;
            }
        }
        return false;
    }
}
