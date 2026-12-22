using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Measures the union of dense canopy along a straight segment, including polygon holes.</summary>
/// <remarks>Only nearby boundary segments can change membership. Splitting there avoids building
/// the complete polygon overlay for every edge of the search grid.</remarks>
internal sealed class DenseForestIndex
{
    private readonly STRtree<LineSegment> _edges = new();
    private readonly STRtree<IPreparedGeometry> _areas = new();

    public DenseForestIndex(IEnumerable<Geometry> geometries)
    {
        foreach (Geometry geometry in geometries)
        {
            foreach (Polygon polygon in PolygonExtracter.GetPolygons(geometry).Cast<Polygon>())
            {
                if (polygon.IsEmpty)
                {
                    continue;
                }
                _areas.Insert(polygon.EnvelopeInternal, PreparedGeometryFactory.Prepare(polygon));
                AddRing(polygon.ExteriorRing);
                for (int i = 0; i < polygon.NumInteriorRings; i++)
                {
                    AddRing(polygon.GetInteriorRingN(i));
                }
            }
        }
        _areas.Build();
        _edges.Build();
    }

    public double Measure(LineString line)
    {
        if (line.Length == 0)
        {
            return 0;
        }
        IList<IPreparedGeometry> areas = _areas.Query(line.EnvelopeInternal);
        if (areas.Count == 0)
        {
            return 0;
        }

        LineSegment segment = new(line.GetCoordinateN(0), line.GetCoordinateN(1));
        RobustLineIntersector intersector = new();
        List<double> cuts = [0, 1];
        foreach (LineSegment edge in _edges.Query(line.EnvelopeInternal))
        {
            intersector.ComputeIntersection(segment.P0, segment.P1, edge.P0, edge.P1);
            for (int i = 0; i < intersector.IntersectionNum; i++)
            {
                double t = segment.ProjectionFactor(intersector.GetIntersection(i));
                if (t is > 0 and < 1)
                {
                    cuts.Add(t);
                }
            }
        }
        cuts.Sort();
        double fraction = 0;
        for (int i = 1; i < cuts.Count; i++)
        {
            double a = cuts[i - 1];
            double b = cuts[i];
            if (b > a)
            {
                Point sample = line.Factory.CreatePoint(segment.PointAlong((a + b) / 2));
                if (areas.Any(area => area.Covers(sample)))
                {
                    fraction += b - a;
                }
            }
        }
        return Math.Min(fraction, 1) * line.Length;
    }

    private void AddRing(LineString ring)
    {
        for (int i = 1; i < ring.NumPoints; i++)
        {
            LineSegment edge = new(ring.GetCoordinateN(i - 1), ring.GetCoordinateN(i));
            _edges.Insert(new Envelope(edge.P0, edge.P1), edge);
        }
    }
}
