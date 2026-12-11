using System.Runtime.CompilerServices;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Overlay;
using NetTopologySuite.Operation.OverlayNG;

namespace CableRoutePlanner.Infrastructure.Forests;

public sealed class CanopyForestGeometry : ICanopyForestGeometry
{
    // Contours live only as long as the owning immutable package's cached block.
    private readonly ConditionalWeakTable<CanopyBlock, BlockContours> _contours = new();

    private sealed class BlockContours(CanopyBlock block)
    {
        public Lazy<Geometry> Known { get; } = new(() => CanopyContours.Build(block, 1));
        public Lazy<Geometry> Dense { get; } = new(() => CanopyContours.Build(block, 2));
    }

    public IReadOnlyList<MapFeature> Apply(IReadOnlyList<MapFeature> features, IReadOnlyList<CanopyBlock> blocks,
        GeoBounds bounds, bool routing, CancellationToken cancellationToken)
    {
        if (blocks.Count == 0)
        {
            return features;
        }
        STRtree<CanopyBlock> index = new();
        foreach (CanopyBlock block in blocks)
        {
            const double width = (double)CanopyBlock.Side / CanopyBlock.ColumnsPerDegree;
            const double height = (double)CanopyBlock.Side / CanopyBlock.RowsPerDegree;
            index.Insert(new Envelope(block.Column * width, (block.Column + 1) * width,
                block.Row * height, (block.Row + 1) * height), block);
        }

        // Keep a halo for display rounding and leave the OSM outline intact.
        Envelope window = new(bounds.West, bounds.East, bounds.South, bounds.North);
        window.ExpandBy(3d / CanopyBlock.ColumnsPerDegree, 3d / CanopyBlock.RowsPerDegree);
        Geometry clipWindow = GeometryFactory.Default.ToGeometry(window);
        WKBReader reader = new();
        List<MapFeature> result = [];
        foreach (MapFeature feature in features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (feature.Kind != TerrainKind.Forest)
            {
                result.Add(feature);
                continue;
            }
            Geometry forest = reader.Read(feature.Wkb);
            Geometry localForest = window.Covers(forest.EnvelopeInternal) ? forest : Areas(OverlayNGRobust.Overlay(forest, clipWindow, SpatialFunction.Intersection));
            IList<CanopyBlock> nearby = index.Query(localForest.EnvelopeInternal);
            Geometry known = Clip(localForest, nearby, 1);
            if (known.IsEmpty)
            {
                result.Add(feature);
                continue;
            }
            Geometry dense = Clip(known, nearby, 2);
            if (routing)
            {
                AddPart(OverlayNGRobust.Overlay(localForest, known, SpatialFunction.Difference), feature);
                AddPart(OverlayNGRobust.Overlay(known, dense, SpatialFunction.Difference), feature with { Id = -3 * feature.Id - 1, Kind = TerrainKind.OpenCanopyForest });
            }
            else
            {
                result.Add(feature with { ForestOutlineWkb = forest.Boundary.AsBinary() });
                AddPart(known, feature with { Id = -3 * feature.Id - 1, Kind = TerrainKind.OpenCanopyForest, ForestAttributes = null });
            }
            AddPart(dense, feature with
            {
                Id = -3 * feature.Id - 2,
                Kind = TerrainKind.DenseForest,
                ForestAttributes = routing ? feature.ForestAttributes : null
            });
        }
        return result;

        Geometry Clip(Geometry target, IList<CanopyBlock> nearby, byte threshold)
        {
            List<Geometry> masks = [];
            foreach (CanopyBlock block in nearby)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BlockContours contours = _contours.GetValue(block, static value => new(value));
                Geometry mask = threshold == 1 ? contours.Known.Value : contours.Dense.Value;
                if (!mask.IsEmpty && target.EnvelopeInternal.Intersects(mask.EnvelopeInternal))
                {
                    masks.Add(mask);
                }
            }
            if (masks.Count == 0)
            {
                return target.Factory.CreatePolygon();
            }
            Geometry union = masks.Count == 1 ? masks[0] : OverlayNGRobust.Union(masks);
            if (!routing && threshold == 2)
            {
                union = Smooth(union);
            }
            return Areas(OverlayNGRobust.Overlay(target, union, SpatialFunction.Intersection));
        }

        void AddPart(Geometry geometry, MapFeature part)
        {
            Geometry area = Areas(geometry);
            if (!area.IsEmpty)
            {
                result.Add(part with { Wkb = area.AsBinary() });
            }
        }
    }

    private static Geometry Areas(Geometry geometry) =>
        geometry.Factory.BuildGeometry(PolygonExtracter.GetPolygons(geometry).Cast<Geometry>().ToList());

    private static Geometry Smooth(Geometry geometry)
    {
        GeometryFactory factory = geometry.Factory;
        List<Geometry> polygons = [];
        foreach (Polygon polygon in PolygonExtracter.GetPolygons(geometry).Cast<Polygon>())
        {
            LinearRing shell = RoundRing(RoundRing(polygon.ExteriorRing));
            LinearRing[] holes = new LinearRing[polygon.NumInteriorRings];
            for (int i = 0; i < holes.Length; i++)
            {
                holes[i] = RoundRing(RoundRing(polygon.GetInteriorRingN(i)));
            }
            polygons.Add(factory.CreatePolygon(shell, holes));
        }
        return GeometryFixer.Fix(factory.BuildGeometry(polygons));

        LinearRing RoundRing(LineString ring)
        {
            Coordinate[] vertices = ring.Coordinates;
            List<Coordinate> rounded = [];
            for (int i = 0; i < vertices.Length - 1; i++)
            {
                Coordinate a = vertices[i], b = vertices[i + 1];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double cells = Math.Max(Math.Abs(dx * CanopyBlock.ColumnsPerDegree), Math.Abs(dy * CanopyBlock.RowsPerDegree));
                if (cells > 0)
                {
                    double fraction = Math.Min(0.25, 0.5 / cells);
                    rounded.Add(new(a.X + dx * fraction, a.Y + dy * fraction));
                    rounded.Add(new(b.X - dx * fraction, b.Y - dy * fraction));
                }
            }
            rounded.Add(rounded[0].Copy());
            return factory.CreateLinearRing(rounded.ToArray());
        }
    }
}
