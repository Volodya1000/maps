using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.LinearReferencing;
using NetTopologySuite.Operation.Union;
using NetTopologySuite.Simplify;

namespace CableRoutePlanner.Infrastructure.Routing;

internal static class ForestBoundaryDetour
{
    // Leave room outside the classified contour when simplifying its small raster steps.
    private const double EdgeClearanceMetres = 2;
    private const double EdgeSimplificationMetres = 1;

    public static List<Coordinate>? Find(TerrainEvaluator evaluator, Coordinate start, Coordinate end,
        CostProfile profile, Envelope? loadedBounds, CancellationToken token)
    {
        LineString leg = new([start, end]);
        List<Geometry> borders = [];
        foreach (TerrainObstacle obstacle in evaluator.Terrain.Index.Query(leg.EnvelopeInternal))
        {
            token.ThrowIfCancellationRequested();
            if (obstacle.Kind == TerrainKind.DenseForest && obstacle.PreparedGeometry.Intersects(leg))
            {
                borders.Add(obstacle.Geometry.Buffer(EdgeClearanceMetres));
            }
        }
        if (borders.Count == 0)
        {
            return null;
        }

        Geometry merged = UnaryUnionOp.Union(borders);
        List<(double Distance, List<Coordinate> Path)> arcs = [];
        LengthIndexedLine direct = new(leg);
        for (int i = 0; i < merged.NumGeometries; i++)
        {
            token.ThrowIfCancellationRequested();
            Polygon forest = (Polygon)merged.GetGeometryN(i);
            LineString ring = (LineString)DouglasPeuckerSimplifier.Simplify(forest.ExteriorRing, EdgeSimplificationMetres);
            Coordinate[] hits = ring.Intersection(leg).Coordinates.OrderBy(direct.Project).ToArray();
            if (hits.Length < 2)
            {
                return null;
            }
            LengthIndexedLine edge = new(ring);
            double entry = edge.Project(hits[0]);
            double exit = edge.Project(hits[^1]);
            List<Coordinate> forward = AlongRing(edge, entry, exit);
            List<Coordinate> backward = AlongRing(edge, exit, entry);
            backward.Reverse();
            double first = Cost(forward);
            double second = Cost(backward);
            if (double.IsPositiveInfinity(Math.Min(first, second)))
            {
                return null;
            }
            arcs.Add((direct.Project(hits[0]), first <= second ? forward : backward));
        }

        List<Coordinate> path = [start];
        foreach ((double _, List<Coordinate> arc) in arcs.OrderBy(arc => arc.Distance))
        {
            path.AddRange(arc);
        }
        path.Add(end);
        return double.IsFinite(Cost(path)) ? path : null;

        double Cost(List<Coordinate> candidate)
        {
            if (loadedBounds is not null && candidate.Any(point => !loadedBounds.Covers(point)))
            {
                return double.PositiveInfinity;
            }
            double cost = 0;
            for (int i = 1; i < candidate.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                EdgeEvaluation? segment = evaluator.EvaluateForSearch(candidate[i - 1], candidate[i]);
                if (segment is null)
                {
                    return double.PositiveInfinity;
                }
                cost += segment.Cost(profile);
            }
            return cost;
        }
    }

    private static List<Coordinate> AlongRing(LengthIndexedLine ring, double start, double end) =>
        start <= end ? [.. ring.ExtractLine(start, end).Coordinates]
            : [.. ring.ExtractLine(start, ring.EndIndex).Coordinates, .. ring.ExtractLine(0, end).Coordinates.Skip(1)];
}
