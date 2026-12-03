using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using NetTopologySuite.Geometries;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Exact mapped spans and confirmed portals that may contact an associated roof.</summary>
internal sealed class UnderpassRoofAccess
{
    private sealed record RoofAccess(
        HashSet<(double X, double Y)> EntrancePoints,
        HashSet<long> NetworkIds);

    private readonly Dictionary<long, RoofAccess> _roofs = [];
    private readonly Dictionary<(double, double, double, double), HashSet<long>> _spanNetworks = [];

    public UnderpassRoofAccess(IReadOnlyList<ProjectedMapFeature> features)
    {
        ProjectedMapFeature[] roofs = features.Where(feature => feature.Feature.Kind == TerrainKind.Building
            && (feature.Feature.UnderpassRoofEntranceNodeIds is { Count: > 0 }
                || feature.Feature.UnderpassElevatedRoofNetworkIds is { Count: > 0 })).ToArray();
        if (roofs.Length == 0)
        {
            return;
        }

        IEnumerable<IGrouping<long, ProjectedMapFeature>> networks = features.Where(feature =>
            feature.Feature.Kind == TerrainKind.PedestrianUnderpassCandidate && feature.Feature.UnderpassTopology is not null)
            .GroupBy(feature => feature.Feature.UnderpassTopology!.NetworkId);
        foreach (IGrouping<long, ProjectedMapFeature> network in networks)
        {
            foreach (ProjectedMapFeature feature in network)
            {
                Coordinate[] coordinates = feature.Geometry.Coordinates;
                for (int index = 0; index < coordinates.Length; index++)
                {
                    Coordinate vertex = coordinates[index];
                    IndexSpan(network.Key, vertex, vertex);
                    if (index > 0)
                    {
                        IndexSpan(network.Key, coordinates[index - 1], vertex);
                    }
                }
            }

            (long NodeId, Coordinate Coordinate)[] entrances = network.SelectMany(feature =>
                Entrances(feature.Feature, feature.Geometry)).ToArray();
            foreach (ProjectedMapFeature roof in roofs)
            {
                long roofId = roof.Feature.Id;
                bool elevated = roof.Feature.UnderpassElevatedRoofNetworkIds?.Contains(network.Key) == true;
                Coordinate[] points = entrances.Where(entrance =>
                        roof.Feature.UnderpassRoofEntranceNodeIds?.Contains(entrance.NodeId) == true
                        || (elevated && roof.Geometry.Covers(new Point(entrance.Coordinate))))
                    .Select(entrance => entrance.Coordinate).ToArray();
                if (points.Length == 0 && !elevated)
                {
                    continue;
                }

                if (!_roofs.TryGetValue(roofId, out RoofAccess? access))
                {
                    access = new([], []);
                    _roofs.Add(roofId, access);
                }

                access.EntrancePoints.UnionWith(points.Select(point => (point.X, point.Y)));
                access.NetworkIds.Add(network.Key);
            }
        }
    }

    private void IndexSpan(long networkId, Coordinate from, Coordinate to)
    {
        (double, double, double, double) key = SpanKey(from, to);
        if (!_spanNetworks.TryGetValue(key, out HashSet<long>? networks))
        {
            networks = [];
            _spanNetworks.Add(key, networks);
        }
        networks.Add(networkId);
    }

    private static (double, double, double, double) SpanKey(Coordinate from, Coordinate to) =>
        from.CompareTo(to) <= 0 ? (from.X, from.Y, to.X, to.Y) : (to.X, to.Y, from.X, from.Y);

    public bool MatchesContact(TerrainObstacle roof, LineString segment, bool traversingUnderpassPortal)
    {
        if (!_roofs.TryGetValue(roof.Id, out RoofAccess? access))
        {
            return false;
        }

        Coordinate from = segment.GetCoordinateN(0);
        Coordinate to = segment.GetCoordinateN(1);
        if (traversingUnderpassPortal && _spanNetworks.TryGetValue(SpanKey(from, to), out HashSet<long>? networks)
            && networks.Overlaps(access.NetworkIds))
        {
            // Final route geometry carries XY only. Coincident edges at different
            // levels can be accepted only if every possible network has roof access.
            return networks.IsSubsetOf(access.NetworkIds);
        }

        bool fromEntrance = access.EntrancePoints.Contains((from.X, from.Y));
        bool toEntrance = access.EntrancePoints.Contains((to.X, to.Y));
        if (!fromEntrance && !toEntrance)
        {
            return false;
        }

        return from.Equals2D(to) || (roof.Geometry.Intersection(segment) is Point { IsEmpty: false } contact
            && ((fromEntrance && contact.Coordinate.Equals2D(from)) || (toEntrance && contact.Coordinate.Equals2D(to))));
    }

    public static IEnumerable<(long NodeId, Coordinate Coordinate)> Entrances(MapFeature feature, Geometry geometry)
    {
        if (feature.Kind != TerrainKind.PedestrianUnderpassCandidate
            || feature.UnderpassTopology is not { } topology
            || geometry is not LineString line || line.NumPoints != topology.NodeIds.Count)
        {
            yield break;
        }

        for (int index = 0; index < topology.NodeIds.Count; index++)
        {
            long nodeId = topology.NodeIds[index];
            if (topology.EntranceNodeIds.Contains(nodeId))
            {
                yield return (nodeId, line.GetCoordinateN(index));
            }
        }
    }
}
