using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Geography;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.IO;

namespace CableRoutePlanner.Infrastructure.Routing;

// Reviews the full final route, independently of grid edges, viewport and display LOD.
internal sealed class RoadContactAnalyzer
{
    private const double ContactToleranceMetres = 0.00001;

    /// <summary>Requires a two-sided local road axis and a transverse passage on both sides of this contact.</summary>
    public static bool AllowsDirectSurfaceCrossing(RoadAttributes? attributes, Geometry road, LineString route, Point contact)
    {
        if (attributes?.Surface is not (RoadSurface.Dirt or RoadSurface.Sand))
        {
            return false;
        }

        return IsTransverse(road, route, contact);
    }

    internal static bool IsTransverse(Geometry road, LineString route, Point contact, bool overhead = false)
    {

        List<Coordinate> roadVectors = IncidentVectors(road, contact);
        List<Coordinate> routeVectors = IncidentVectors(route, contact);
        if (roadVectors.Count < 2 || routeVectors.Count != 2)
        {
            return false;
        }

        Coordinate axis = roadVectors[0];
        double axisLength = Math.Sqrt(axis.X * axis.X + axis.Y * axis.Y);
        // A road endpoint, bend or ambiguous junction supplies no verified transverse axis.
        if (!roadVectors.Any(vector => axis.X * vector.X + axis.Y * vector.Y < 0)
            || roadVectors.Any(vector => Math.Abs(axis.X * vector.Y - axis.Y * vector.X)
                > ContactToleranceMetres * axisLength))
        {
            return false;
        }

        double firstSide = axis.X * routeVectors[0].Y - axis.Y * routeVectors[0].X;
        double secondSide = axis.X * routeVectors[1].Y - axis.Y * routeVectors[1].X;
        bool sideToSide = firstSide * secondSide < 0;
        return routeVectors.All(vector =>
        {
            double length = Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y);
            double cosine = Math.Abs(axis.X * vector.X + axis.Y * vector.Y) / (axisLength * length);
            double angle = Math.Acos(Math.Min(1, cosine)) * 180 / Math.PI;
            return overhead ? TerrainTraversalPolicy.AllowsOverheadRoadContact(angle, sideToSide)
                : TerrainTraversalPolicy.AllowsTransverseRoadContact(angle, sideToSide);
        });
    }

    internal static Coordinate[] ContactBoundary(Geometry road, Point contact)
    {
        List<Coordinate> vectors = IncidentVectors(road, contact);
        Coordinate first = vectors[0];
        Coordinate opposite = vectors.First(vector => first.X * vector.X + first.Y * vector.Y < 0);
        return [new(contact.X + first.X, contact.Y + first.Y), new(contact.X + opposite.X, contact.Y + opposite.Y)];
    }

    private static List<Coordinate> IncidentVectors(Geometry geometry, Point contact)
    {
        List<Coordinate> result = [];
        if (geometry is GeometryCollection collection)
        {
            foreach (Geometry part in collection.Geometries)
            {
                result.AddRange(IncidentVectors(part, contact));
            }
        }
        else if (geometry is LineString line)
        {
            for (int index = 1; index < line.NumPoints; index++)
            {
                Coordinate a = line.GetCoordinateN(index - 1);
                Coordinate b = line.GetCoordinateN(index);
                if (new LineSegment(a, b).Distance(contact.Coordinate) > ContactToleranceMetres)
                {
                    continue;
                }
                Add(a);
                Add(b);
            }
        }
        return result;

        void Add(Coordinate endpoint)
        {
            if (endpoint.Distance(contact.Coordinate) > ContactToleranceMetres)
            {
                result.Add(new(endpoint.X - contact.X, endpoint.Y - contact.Y));
            }
        }
    }

    private sealed record Road(long Id, Geometry Geometry);
    private readonly STRtree<Road> _index = new();
    private readonly LocalProjection _projection;

    public RoadContactAnalyzer(IReadOnlyList<MapFeature> features, LocalProjection projection)
        : this(ProjectRoads(features, projection), projection) { }

    public RoadContactAnalyzer(IEnumerable<(long Id, Geometry Geometry)> roads, LocalProjection projection)
    {
        _projection = projection;
        foreach ((long id, Geometry geometry) in roads)
        {
            _index.Insert(geometry.EnvelopeInternal, new Road(id, geometry));
        }
        _index.Build();
    }

    private static IEnumerable<(long Id, Geometry Geometry)> ProjectRoads(IReadOnlyList<MapFeature> features, LocalProjection projection)
    {
        var reader = new WKBReader();
        return features.Where(feature => feature.Kind is TerrainKind.Road or TerrainKind.BridgeCandidate)
            .Select(feature => (feature.Id, projection.Forward(reader.Read(feature.Wkb))));
    }

    public IReadOnlyList<RouteRoadContact> Analyze(IReadOnlyList<Coordinate> route, CancellationToken cancellationToken = default)
    {
        if (route.Count < 2)
        { return []; }
        LineString line = new(route.ToArray());
        List<RouteRoadContact> contacts = [];
        Dictionary<long, Road> candidates = [];
        for (int i = 1; i < route.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Envelope segmentBounds = new(route[i - 1], route[i]);
            foreach (Road road in _index.Query(segmentBounds))
            { candidates.TryAdd(road.Id, road); }
        }
        foreach (Road road in candidates.Values.OrderBy(road => road.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Append(road.Geometry.Intersection(line), road.Id);
        }
        return contacts.AsReadOnly();

        void Append(Geometry geometry, long roadId)
        {
            if (geometry.IsEmpty)
            { return; }
            switch (geometry)
            {
                case GeometryCollection collection:
                    foreach (Geometry part in collection.Geometries)
                    { Append(part, roadId); }
                    break;
                case Point point:
                    AddContact(point, RoadContactKind.Crossing);
                    break;
                case LineString shared:
                    AddContact(shared, RoadContactKind.SharedSection);
                    break;
            }

            void AddContact(Geometry contact, RoadContactKind kind) => contacts.Add(new RouteRoadContact(
                roadId, kind, Array.AsReadOnly(contact.Coordinates.Select(_projection.Inverse).ToArray())));
        }
    }
}
