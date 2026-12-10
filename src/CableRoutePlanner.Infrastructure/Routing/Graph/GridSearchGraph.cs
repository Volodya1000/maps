using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace CableRoutePlanner.Infrastructure.Routing;

/// <summary>Binds one leg and cost profile to a regular mesh and its explicit transition portals.</summary>
/// <remarks>
/// Grid nodes precede portal vertices, then the two arbitrary endpoints. Topology and
/// neighbour ordering match the original grid search. Every connector and portal edge
/// is checked in full; only grid-to-grid facts use the calculation's shared edge cache.
/// This object belongs to one synchronous search and is not registered in DI.
/// </remarks>
internal sealed class GridSearchGraph : IRoutingGraph
{
    internal const int ConnectionRadiusCells = 8;
    private const int MaximumDirectConnectionCells = 2;
    private readonly GridMesh _mesh;
    private readonly TerrainEvaluator _evaluator;
    private readonly GridEdgeEvaluationCache _edges;
    private readonly Coordinate _start;
    private readonly Coordinate _destination;
    private readonly Coordinate[] _portalNodes;
    private readonly int _portalStartId;
    private readonly Dictionary<int, double> _fromStart;
    private readonly Dictionary<int, double> _toEnd;
    private readonly Dictionary<int, List<(int Id, double Cost)>> _portalConnections = [];
    // Index the same 17 x 17 connector windows in integer grid space. Distant
    // entrances need no terrain overlays until A* reaches their neighbourhood.
    private readonly STRtree<int> _entranceWindows = new();
    private readonly Dictionary<int, int> _gridInsertionPositions = [];
    private readonly Dictionary<int, Dictionary<int, double>> _entranceLinks = [];
    private readonly CancellationToken _cancellationToken;
    private readonly double? _direct;
    private int _rejectedConnections;

    public CostProfile Profile { get; }
    public int StartNodeId { get; }
    public int DestinationNodeId { get; }
    public int NodeCount => DestinationNodeId + 1;
    public int ExpandedNodes { get; private set; }

    public GridSearchGraph(Coordinate start, Coordinate destination, GridMesh mesh, CostProfile profile,
        TerrainEvaluator evaluator, GridEdgeEvaluationCache edges, CancellationToken cancellationToken,
        ILogger? logger = null, Guid calculationId = default, int legIndex = 0)
    {
        _cancellationToken = cancellationToken;
        _start = start;
        _destination = destination;
        _mesh = mesh;
        Profile = profile;
        _evaluator = evaluator;
        _edges = edges;
        IReadOnlyList<GridPortal> portals = mesh.Portals ?? [];
        _portalNodes = portals.SelectMany(portal => portal.Coordinates).ToArray();
        _portalStartId = mesh.Nodes.Length;
        StartNodeId = _portalStartId + _portalNodes.Length;
        DestinationNodeId = StartNodeId + 1;
        (_fromStart, _toEnd, _direct) = PrepareConnections(portals, logger, calculationId, legIndex, cancellationToken);
    }

    /// <summary>Prepares only endpoint/portal links; regular-grid facts remain lazy.</summary>
    /// <remarks>
    /// Keep start, destination, portal and direct-segment evaluation in this order.
    /// Connections are priced for this profile and owned by this graph; the shared
    /// edge cache stores profile-independent facts only. A second builder would
    /// need the same geometry/ID state without another consumer of these links.
    /// </remarks>
    private (Dictionary<int, double> FromStart, Dictionary<int, double> ToEnd, double? Direct)
        PrepareConnections(IReadOnlyList<GridPortal> portals, ILogger? logger, Guid calculationId, int legIndex,
            CancellationToken cancellationToken)
    {
        Dictionary<int, double> fromStart = Connect(_start, cancellationToken);
        Dictionary<int, double> toEnd = Connect(_destination, cancellationToken);
        ConnectPortals(portals, fromStart, toEnd, cancellationToken);
        double? direct = _start.Distance(_destination) <= _mesh.CellSizeMetres * MaximumDirectConnectionCells
            ? Cost(_start, _destination) : null;
        if ((fromStart.Count == 0 || toEnd.Count == 0) && direct is null)
        {
            LogConnections(logger, calculationId, legIndex, fromStart.Count, toEnd.Count, direct);
            throw new PlanningException(
                $"Точка не соединяется с узлами сетки {_mesh.CellSizeMetres:F0} м. "
                + "Это может быть препятствие либо ограничение разрешения сетки; физическая непроходимость не доказана.",
                PlanningErrorReason.GridConnectionUnavailable);
        }
        return (fromStart, toEnd, direct);
    }

    internal void LogConnections(ILogger logger, Guid calculationId, int legIndex) =>
        LogConnections(logger, calculationId, legIndex, _fromStart.Count, _toEnd.Count, _direct);

    private void LogConnections(ILogger? logger, Guid calculationId, int legIndex, int start, int end, double? direct)
    {
        if (logger?.IsEnabled(LogLevel.Debug) == true)
        {
            int gridLinks = _entranceLinks.Values.Sum(links => links.Count);
            int portalEdges = _portalConnections.Values.Sum(links => links.Count) - gridLinks;
            RoutingLog.GraphConnectionsLog(logger, calculationId, Profile.Name, legIndex,
                start, end, _portalNodes.Length, gridLinks, portalEdges, _rejectedConnections, direct is not null);
        }
    }

    public Coordinate GetCoordinate(int id) => id == StartNodeId
        ? _start
        : id == DestinationNodeId ? _destination
            : id < _portalStartId ? _mesh.Nodes[id] : _portalNodes[id - _portalStartId];

    /// <summary>Uses the profile's minimum per-metre weight, so clearings cannot make A* overestimate.</summary>
    public double EstimateRemainingCost(int nodeId) =>
        GetCoordinate(nodeId).Distance(_destination) * Profile.MinimumCostPerMetre;

    public IEnumerable<(int Id, double Cost)> Neighbours(int nodeId)
    {
        ExpandedNodes++;
        if (nodeId == StartNodeId)
        {
            foreach (KeyValuePair<int, double> connection in _fromStart)
            { yield return (connection.Key, connection.Value); }
            if (_direct is { } directCost)
            { yield return (DestinationNodeId, directCost); }
            yield break;
        }

        if (_toEnd.TryGetValue(nodeId, out double finish))
        { yield return (DestinationNodeId, finish); }
        if (nodeId >= _portalStartId)
        {
            if (_gridInsertionPositions.ContainsKey(nodeId))
            {
                MaterializeEntrance(nodeId);
            }
            if (_portalConnections.TryGetValue(nodeId, out List<(int Id, double Cost)>? connections))
            {
                foreach ((int neighbour, double cost) in connections)
                { yield return (neighbour, cost); }
            }
            yield break;
        }

        int column = nodeId % _mesh.Columns;
        int row = nodeId / _mesh.Columns;
        foreach (int portalId in _entranceWindows.Query(new Envelope(column, column, row, row)).OrderBy(id => id))
        {
            if (MaterializeEntrance(portalId).TryGetValue(nodeId, out double cost))
            {
                yield return (portalId, cost);
            }
        }

        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if ((dx == 0 && dy == 0) || column + dx < 0 || column + dx >= _mesh.Columns
                    || row + dy < 0 || row + dy >= _mesh.Rows)
                { continue; }
                int next = (row + dy) * _mesh.Columns + column + dx;
                if (_edges.Get(nodeId, next)?.Cost(Profile) is { } cost)
                { yield return (next, cost); }
            }
        }
    }

    /// <summary>Connects an arbitrary endpoint to a bounded square of nearby grid nodes.</summary>
    /// <remarks>
    /// Eight cells preserve the existing coarse-grid reachability. Coordinates are
    /// rounded with ties-to-even to the nearest column/row, then clipped to the
    /// loaded mesh bounds. The square is enumerated row first, not sorted by distance.
    /// Every candidate segment must pass the same evaluator used for grid edges.
    /// </remarks>
    private Dictionary<int, double> Connect(Coordinate point, CancellationToken cancellationToken)
    {
        int column = (int)Math.Round((point.X - _mesh.Minimum.X) / _mesh.CellSizeMetres);
        int row = (int)Math.Round((point.Y - _mesh.Minimum.Y) / _mesh.CellSizeMetres);
        int firstRow = Math.Max(0, row - ConnectionRadiusCells);
        int lastRow = Math.Min(_mesh.Rows - 1, row + ConnectionRadiusCells);
        int firstColumn = Math.Max(0, column - ConnectionRadiusCells);
        int lastColumn = Math.Min(_mesh.Columns - 1, column + ConnectionRadiusCells);
        Dictionary<int, double> connections = [];
        for (int y = firstRow; y <= lastRow; y++)
        {
            for (int x = firstColumn; x <= lastColumn; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int id = y * _mesh.Columns + x;
                if (_edges.GetConnector(point, id)?.Cost(Profile) is { } cost)
                { connections[id] = cost; }
                else
                { _rejectedConnections++; }
            }
        }
        return connections;
    }

    private double? Cost(Coordinate from, Coordinate to, bool traversingUnderpassPortal = false) =>
        _evaluator.EvaluateForSearch(from, to, traversingUnderpassPortal)?.Cost(Profile);

    private void ConnectPortals(IReadOnlyList<GridPortal> portals,
        Dictionary<int, double> fromStart, Dictionary<int, double> toEnd, CancellationToken cancellationToken)
    {
        int offset = 0;
        bool needsStartPortal = fromStart.Count == 0;
        bool needsEndPortal = toEnd.Count == 0;
        Dictionary<(long Network, long Node), int> networkNodes = [];
        foreach (GridPortal portal in portals)
        {
            int firstId = _portalStartId + offset;
            if (portal.UnderpassTopology is { } topology)
            {
                for (int index = 0; index < portal.Coordinates.Length; index++)
                {
                    (long, long) key = (topology.NetworkId, topology.NodeIds[index]);
                    int current = firstId + index;
                    if (networkNodes.TryGetValue(key, out int other)
                        && GetCoordinate(other).Equals2D(GetCoordinate(current)))
                    {
                        AddPortalConnection(other, current, 0);
                        AddPortalConnection(current, other, 0);
                    }
                    networkNodes[key] = current;
                    if (topology.EntranceNodeIds.Contains(topology.NodeIds[index]))
                    {
                        ConnectPortalEnd(current, needsStartPortal ? fromStart : null,
                            needsEndPortal ? toEnd : null, cancellationToken);
                    }
                }
            }
            for (int index = 1; index < portal.Coordinates.Length; index++)
            {
                int previous = firstId + index - 1;
                int current = firstId + index;
                if (Cost(GetCoordinate(previous), GetCoordinate(current), portal.UnderpassTopology is not null) is { } cost)
                {
                    AddPortalConnection(previous, current, cost);
                    AddPortalConnection(current, previous, cost);
                }
            }
            if (portal.UnderpassTopology is null)
            {
                ConnectPortalEnd(firstId, needsStartPortal ? fromStart : null,
                    needsEndPortal ? toEnd : null, cancellationToken);
                ConnectPortalEnd(firstId + portal.Coordinates.Length - 1, needsStartPortal ? fromStart : null,
                    needsEndPortal ? toEnd : null, cancellationToken);
            }
            offset += portal.Coordinates.Length;
        }
    }

    private void ConnectPortalEnd(int portalId, Dictionary<int, double>? fromStart,
        Dictionary<int, double>? toEnd, CancellationToken cancellationToken)
    {
        Coordinate portal = GetCoordinate(portalId);
        if (fromStart is not null)
        {
            ConnectEndpointToPortal(_start, portal, portalId, fromStart, cancellationToken);
        }
        if (toEnd is not null)
        {
            ConnectEndpointToPortal(portal, _destination, portalId, toEnd, cancellationToken);
        }
        int column = (int)Math.Round((portal.X - _mesh.Minimum.X) / _mesh.CellSizeMetres);
        int row = (int)Math.Round((portal.Y - _mesh.Minimum.Y) / _mesh.CellSizeMetres);
        _entranceWindows.Insert(new Envelope(column - ConnectionRadiusCells, column + ConnectionRadiusCells,
            row - ConnectionRadiusCells, row + ConnectionRadiusCells), portalId);
        _gridInsertionPositions[portalId] = _portalConnections.GetValueOrDefault(portalId)?.Count ?? 0;
    }

    private Dictionary<int, double> MaterializeEntrance(int portalId)
    {
        if (!_entranceLinks.TryGetValue(portalId, out Dictionary<int, double>? links))
        {
            links = Connect(GetCoordinate(portalId), _cancellationToken);
            _entranceLinks.Add(portalId, links);
            if (!_portalConnections.TryGetValue(portalId, out List<(int Id, double Cost)>? neighbours))
            {
                neighbours = [];
                _portalConnections.Add(portalId, neighbours);
            }
            // Preserve the original tie order, including entrances shared by underground edges.
            neighbours.InsertRange(_gridInsertionPositions[portalId], links.Select(link => (link.Key, link.Value)));
        }
        return links;
    }

    /// <summary>Preserves narrow mapped access when an eligible portal and endpoint have no intervening grid node.</summary>
    private void ConnectEndpointToPortal(Coordinate from, Coordinate to, int portalId,
        Dictionary<int, double> connections, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        double fromColumn = Math.Round((from.X - _mesh.Minimum.X) / _mesh.CellSizeMetres);
        double fromRow = Math.Round((from.Y - _mesh.Minimum.Y) / _mesh.CellSizeMetres);
        double toColumn = Math.Round((to.X - _mesh.Minimum.X) / _mesh.CellSizeMetres);
        double toRow = Math.Round((to.Y - _mesh.Minimum.Y) / _mesh.CellSizeMetres);
        if (Math.Abs(fromColumn - toColumn) > ConnectionRadiusCells
            || Math.Abs(fromRow - toRow) > ConnectionRadiusCells)
        {
            return;
        }
        if (Cost(from, to) is { } cost)
        {
            connections[portalId] = cost;
        }
        else
        {
            _rejectedConnections++;
        }
    }

    private void AddPortalConnection(int from, int to, double cost)
    {
        if (!_portalConnections.TryGetValue(from, out List<(int Id, double Cost)>? connections))
        {
            connections = [];
            _portalConnections[from] = connections;
        }
        connections.Add((to, cost));
    }
}
