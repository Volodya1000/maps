using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.Interactivity;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using System.Globalization;
using Mapsui;
using Mapsui.Extensions;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Projections;
using Mapsui.Styles;
using Mapsui.Tiling.Layers;
using Mapsui.UI.Avalonia;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.LinearReferencing;
using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace CableRoutePlanner.UI.MapAdapters;

public sealed partial class MapsuiMapAdapter : IMapAdapter
{
    private readonly Subject<(GeoBounds Bounds, double Resolution)> _viewportChanged = new();
    private readonly Subject<GeoCoordinate> _pointAdded = new();
    private readonly Subject<(Guid Id, GeoCoordinate Coordinate)> _pointMoved = new();
    private readonly Subject<Guid> _waypointSelected = new();
    private readonly Subject<double> _northIndicatorRotationChanged = new();
    private readonly Subject<int> _routeVertexSelected = new();
    private readonly Subject<MapViewportState> _viewportStateChanged = new();
    private readonly Subject<(GeoCoordinate Coordinate, double Resolution)> _roadTapped = new();
    private readonly IGeodataRepository? _geodata;
    private IReadOnlyList<MapFeature> _inspectionFeatures = [];
    private const double RoadHitRadiusPixels = 12;
    private const double MaximumRoadHitRadiusMercatorMetres = 1000;

    public IObservable<(GeoBounds Bounds, double Resolution)> ViewportChangedStream => _viewportChanged.AsObservable();
    public IObservable<GeoCoordinate> PointAddedStream => _pointAdded.AsObservable();
    public IObservable<(Guid Id, GeoCoordinate Coordinate)> PointMovedStream => _pointMoved.AsObservable();
    public IObservable<Guid> WaypointSelectedStream => _waypointSelected.AsObservable();
    public IObservable<double> NorthIndicatorRotationChangedStream => _northIndicatorRotationChanged.AsObservable();
    public IObservable<int> RouteVertexSelectedStream => _routeVertexSelected.AsObservable();
    public IObservable<MapViewportState> ViewportStateChangedStream => _viewportStateChanged.AsObservable();
    public IObservable<(GeoCoordinate Coordinate, double Resolution)> RoadTappedStream => _roadTapped.AsObservable();
    private const double MapReloadDistanceViewportFraction = 0.25;

    private const double MapReloadResolutionRatio = 1.25;
    private readonly MapControl _control;
    private readonly Dispatcher _dispatcher;
    private readonly GeoBounds _bounds;

    private readonly MemoryLayer _base;

    private readonly OfflineRasterLayer? _tiledBase;

    private readonly MapAnnotationLayer _annotations;

    private readonly MemoryLayer _routes = new("Маршруты")
    {
        Style = null
    };

    private readonly MemoryLayer _progress = new("Пройденный маршрут")
    {
        Style = null
    };

    private readonly MemoryLayer _roadContacts = new("Пересечения с дорогами") { Style = null };

    private readonly MemoryLayer _points = new("Точки")
    {
        Style = null
    };

    private readonly MemoryLayer _elevationCursor = new("Курсор профиля высот") { Style = null };

    private readonly MemoryLayer _location = new("Моё местоположение")
    {
        Style = null
    };

    private readonly MemoryLayer _routeVertices = new("Вершины маршрута")
    {
        Style = null
    };

    private IReadOnlyList<WaypointRow> _waypoints = [];

    private IReadOnlyList<RouteVertexRow> _vertices = [];

    private const double ChildMarkerSpacingPixels = 48;

    private const double UnderpassDisplayHalfLengthMetres = 8;
    // Saved proposals contain a road contact, not surveyed mast positions.
    private const double OverheadDisplayHalfLengthMetres = 8;

    private static readonly Lazy<int> UnderpassSymbolId = new(() =>
    {
        using Stream resource = typeof(MapsuiMapAdapter).Assembly.GetManifestResourceStream(
            "CableRoutePlanner.UI.Assets.underpass.svg")
            ?? throw new InvalidOperationException("Underpass symbol resource is missing.");
        MemoryStream bitmap = new();
        resource.CopyTo(bitmap);
        bitmap.Position = 0;
        return BitmapRegistry.Instance.Register(bitmap);
    });

    private readonly Dictionary<int, double> _vertexVisibility = [];

    private CancellationTokenSource _featurePreparation = new();

    private bool _fitQueued;

    private bool _cameraWasUsed;

    private bool _disposed;

    private bool _initialized;

    private bool _routeExtentShown;

    private MapViewportState? _restoredViewportState;

    public MapViewportState? CurrentViewportState { get; private set; }

    private bool _following;

    private LocationMeasurement? _lastLocation;

    private HeadingMeasurement? _lastHeading;

    private bool _lastLocationInsideCoverage;

    private readonly MRect _extent;

    private readonly MapsuiPointerInteraction _pointerInteraction;

    private Viewport? _lastMapDataViewport;

    public event Action<GeoBounds, double>? ViewportChanged;

    public event Action<GeoCoordinate>? PointAdded;

    public event Action<Guid, GeoCoordinate>? PointMoved;

    public event Action<Guid>? WaypointSelected;

    public event Action<double>? NorthIndicatorRotationChanged;

    public event Action<int>? RouteVertexSelected;

    public event Action? ManualCameraUsed;

    public bool IsFollowing => _following;

    public MapsuiMapAdapter(MapControl control, GeoBounds bounds)
        : this(control, bounds, null)
    {
    }

    public MapsuiMapAdapter(MapControl control, GeoBounds bounds, IGeodataRepository? geodata)
    {
        _control = control;
        _dispatcher = Dispatcher.UIThread;
        _geodata = geodata;
        _bounds = bounds;
        _annotations = new(() => control.Map.Navigator.Viewport)
        {
            CurrentPackage = geodata is null ? null : () => geodata.Info
        };
        _base = new MemoryLayer("Офлайн OSM")
        {
            Style = null
        };
        control.Map = new Mapsui.Map
        {
            CRS = "EPSG:3857",
            BackColor = MapsuiStyleFactory.MapBackground
        };
        if (geodata is null)
        {
            control.Map.Layers.Add(_base);
        }
        else
        {
            var source = new Layer("Офлайн OSM")
            {
                DataSource = new GeodataFeatureProvider(geodata),
                Style = null
            };
            _tiledBase = new OfflineRasterLayer(source, geodata as IMapPreviewRepository, control.Map.Navigator,
                Avalonia.Controls.TopLevel.GetTopLevel(control)?.RenderScaling ?? 1);
            control.Map.Layers.Add(_tiledBase);
            if (geodata.Info.Coverage is not null)
            {
                control.Map.Layers.Add(new OfflineCoverageLayer(geodata.Info));
            }
            _annotations.DataSource = new MapAnnotationFeatureProvider(geodata);
        }
        control.Map.Layers.Add(_routes);
        control.Map.Layers.Add(_annotations);
        control.Map.Layers.Add(_progress);
        control.Map.Layers.Add(_roadContacts);
        control.Map.Layers.Add(_routeVertices);
        control.Map.Layers.Add(_placeSearch);
        control.Map.Layers.Add(_points);
        control.Map.Layers.Add(_elevationCursor);
        control.Map.Layers.Add(_location);
        (double x, double y) = SphericalMercator.FromLonLat(
            (bounds.West + bounds.East) / 2,
            (bounds.South + bounds.North) / 2);
        Coordinate bottomLeft = Project(new GeoCoordinate(bounds.South, bounds.West));
        Coordinate topRight = Project(new GeoCoordinate(bounds.North, bounds.East));
        _extent = new MRect(bottomLeft.X, bottomLeft.Y, topRight.X, topRight.Y);
        control.Map.Navigator.Limiter = new OfflineViewportLimiter(_extent);
        control.Map.Navigator.RotationLock = false;
        _pointerInteraction = new MapsuiPointerInteraction(
            control,
            () => _waypoints,
            () => _vertices.Where(vertex => vertex.IsSelected
                || _control.Map.Navigator.Viewport.Resolution <= _vertexVisibility[vertex.Number]).ToArray(),
            ToScreen,
            ToGeo,
            coordinate => { _pointAdded.OnNext(coordinate); PointAdded?.Invoke(coordinate); },
            (id, coordinate) => { _pointMoved.OnNext((id, coordinate)); PointMoved?.Invoke(id, coordinate); },
            id => { _waypointSelected.OnNext(id); WaypointSelected?.Invoke(id); },
            RenderPoints,
            number => { _routeVertexSelected.OnNext(number); RouteVertexSelected?.Invoke(number); },
            UserUsedCamera,
            SetRotation,
            coordinate => _roadTapped.OnNext((coordinate, _control.Map.Navigator.Viewport.Resolution)));
        control.Map.Navigator.CenterOnAndZoomTo(new MPoint(x, y), 7);
        control.AddHandler(
            Avalonia.Input.InputElement.PointerPressedEvent,
            _pointerInteraction.Pressed,
            RoutingStrategies.Tunnel,
            true);
        control.AddHandler(Avalonia.Input.InputElement.PointerMovedEvent, _pointerInteraction.Moved, RoutingStrategies.Tunnel, true);
        control.AddHandler(
            Avalonia.Input.InputElement.PointerReleasedEvent,
            _pointerInteraction.Released,
            RoutingStrategies.Tunnel,
            true);
        control.PointerCaptureLost += _pointerInteraction.CaptureLost;
        control.SizeChanged += OnMapSizeChanged;
        control.AddHandler(InputElement.PointerWheelChangedEvent, WheelChanged, RoutingStrategies.Tunnel, true);
        control.Map.Navigator.ViewportChanged += OnViewportChanged;
    }

    public void InitializeViewport(MapViewportState? restoredState = null)
    {
        _restoredViewportState = restoredState is { IsValid: true } ? restoredState : null;
        if (_restoredViewportState is not null)
        {
            _cameraWasUsed = true;
            _routeExtentShown = true;
        }

        _initialized = true;
        QueueInitialViewport();
    }

    private void OnMapSizeChanged(object? sender, SizeChangedEventArgs e) => QueueInitialViewport();

    private void QueueInitialViewport()
    {
        if (!_initialized || _fitQueued || _disposed)
        {
            return;
        }

        _fitQueued = true;
        _dispatcher.Post(() =>
        {
            _fitQueued = false;
            if (_disposed)
            {
                return;
            }

            Viewport viewport = _control.Map.Navigator.Viewport;
            if (viewport.Width > 0 && viewport.Height > 0)
            {
                if (TryFocusPendingSearchExtent())
                {
                    return;
                }
                if (_restoredViewportState is { } restored)
                {
                    _control.Map.Navigator.SetViewport(viewport with
                    {
                        CenterX = restored.CenterX,
                        CenterY = restored.CenterY,
                        Resolution = restored.Resolution,
                        Rotation = restored.Rotation
                    }, 0);
                    _restoredViewportState = null;
                }
                else if (!_cameraWasUsed)
                {
                    _control.Map.Navigator.ZoomToBox(_extent);
                }
                // Layout can already have fitted this exact camera before activation.
                // Navigator then emits no change; still publish the first valid reading.
                if (CurrentViewportState is null)
                {
                    OnViewportChanged(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Navigator.Viewport)));
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private void WheelChanged(object? sender, PointerWheelEventArgs e) => UserUsedCamera();

    internal static Coordinate Project(GeoCoordinate p)
    {
        (double x, double y) = SphericalMercator.FromLonLat(p.Longitude, p.Latitude);
        return new(x, y);
    }

    public async Task SetFeaturesAsync(IReadOnlyList<MapFeature> features)
    {
        if (_disposed || _tiledBase is not null)
        {
            return;
        }

        CancellationTokenSource previous = _featurePreparation;
        CancellationTokenSource current = new();
        _featurePreparation = current;
        previous.Cancel();
        previous.Dispose();
        CancellationToken cancellationToken = current.Token;
        MapFeature[] snapshot = features.ToArray();
        _inspectionFeatures = snapshot;
        double metresPerPixel = _control.Map.Navigator.Viewport.Resolution;
        try
        {
            (IFeature[] Terrain, IFeature[] Annotations) prepared = await Task.Run(() =>
                (PrepareFeatures(snapshot, cancellationToken, metresPerPixel, includeAnnotations: false),
                    PrepareAnnotations(snapshot, cancellationToken, new DataPackageInfo("direct", _bounds, "", false, ""),
                        annotationResolution: metresPerPixel)), cancellationToken);
            void Publish()
            {
                if (_disposed || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                _base.Features = prepared.Terrain;
                _annotations.SetFeatures(prepared.Annotations);
                _base.DataHasChanged();
                _control.RefreshGraphics();
            }

            // A closed or superseded map must not schedule work on a later UI session.
            cancellationToken.ThrowIfCancellationRequested();
            if (_dispatcher.CheckAccess())
            {
                Publish();
            }
            else
            {
                await _dispatcher.InvokeAsync(Publish, default, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer viewport or disposal replaced this preparation.
        }
    }

    public async Task<MapFeature?> FindRoadAsync(GeoCoordinate coordinate, double resolution, CancellationToken cancellationToken)
    {
        double radius = Math.Min(resolution * RoadHitRadiusPixels, MaximumRoadHitRadiusMercatorMetres);
        Coordinate centre = Project(coordinate);
        IReadOnlyList<MapFeature> features = _inspectionFeatures;
        if (_geodata is not null)
        {
            (double west, double south) = SphericalMercator.ToLonLat(centre.X - radius, centre.Y - radius);
            (double east, double north) = SphericalMercator.ToLonLat(centre.X + radius, centre.Y + radius);
            // Inspect source geometry and attributes, never display LOD or raster features.
            features = await _geodata.QueryAsync(new(west, south, east, north), cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        WKBReader reader = new();
        MercatorTransformer projection = new();
        NetTopologySuite.Geometries.Point point = new(centre);
        return features.Where(feature => feature.Kind is TerrainKind.Road or TerrainKind.BridgeCandidate)
            .Select(feature => (Feature: feature, Distance: projection.Transform(reader.Read(feature.Wkb)).Distance(point)))
            .Where(hit => hit.Distance <= radius)
            .OrderBy(hit => hit.Distance).ThenBy(hit => hit.Feature.Id)
            .Select(hit => hit.Feature).FirstOrDefault();
    }

    internal static IFeature[] PrepareFeatures(
        IReadOnlyList<MapFeature> features,
        CancellationToken cancellationToken,
        double metresPerPixel = 0,
        bool includeAnnotations = true,
        MRect? canopyExtent = null, bool directTile = false, IReadOnlyList<MapTrail>? trails = null)
    {
        var reader = new WKBReader();
        var transform = new MercatorTransformer();
        var terrainStyles = new Dictionary<TerrainKind, IReadOnlyList<IStyle>>();
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<long, Geometry> roads = [];
        if (metresPerPixel <= MapsuiStyleFactory.UnderpassLineMaxResolution)
        {
            HashSet<long> linkedRoads = features
                .Where(feature => feature is { Kind: TerrainKind.PedestrianUnderpassCandidate, UnderpassTopology: null })
                .SelectMany(feature => feature.UnderpassRoadIds ?? []).ToHashSet();
            if (linkedRoads.Count > 0)
            {
                foreach (MapFeature road in features.Where(feature => feature.Kind == TerrainKind.Road && linkedRoads.Contains(feature.Id)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    roads.Add(road.Id, transform.Transform(reader.Read(road.Wkb)));
                }
            }
        }
        MapFeature[] measuredForests = features.Where(feature => feature.CanopyBlocks.Count > 0).ToArray();
        bool measured = measuredForests.Length > 0;
        bool drawGrid = directTile && canopyExtent is not null;
        List<(int Order, IFeature Feature)> terrain = features
            .Where(feature => !drawGrid || feature.CanopyBlocks.Count == 0)
            .Where(feature => !measured || feature.Kind != TerrainKind.Clearing
                || metresPerPixel <= MapsuiStyleFactory.TrailAndCutlineMaxResolution)
            .Where(feature => feature.Kind is not (TerrainKind.OverheadGasPipeline or TerrainKind.Settlement
                or TerrainKind.Railway or TerrainKind.RailwayBridge or TerrainKind.RailwayTunnel)
                && (feature.Kind != TerrainKind.PedestrianUnderpassCandidate || metresPerPixel <= MapsuiStyleFactory.UnderpassLineMaxResolution))
            .Select(f =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry geometry = f.Kind == TerrainKind.Road && roads.TryGetValue(f.Id, out Geometry? linkedRoad)
                ? linkedRoad : transform.Transform(reader.Read(f.Wkb));
            if (f.Kind == TerrainKind.PedestrianUnderpassCandidate)
            {
                geometry = DisplayUnderpassSpan(f, geometry, roads);
            }
            var feature = new GeometryFeature(geometry);
            if (!terrainStyles.TryGetValue(f.Kind, out IReadOnlyList<IStyle>? styles))
            {
                styles = MapsuiStyleFactory.ForTerrain(f.Kind, metresPerPixel);
                terrainStyles.Add(f.Kind, styles);
            }
            foreach (IStyle style in styles)
            {
                feature.Styles.Add(style);
            }

            (int Order, IFeature Feature) prepared = (MapsuiStyleFactory.DrawingOrder(f.Kind), feature);
            return prepared;
        }).ToList();
        if (drawGrid && measured)
        {
            terrain.Add((MapsuiStyleFactory.DrawingOrder(TerrainKind.OpenCanopyForest), new CanopyTileFeature(canopyExtent!, measuredForests)));
        }
        else if (measured)
        {
            Envelope bounds = transform.Transform(reader.Read(measuredForests[0].Wkb)).EnvelopeInternal;
            MRect extent = canopyExtent ?? new MRect(bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
            terrain.Add((MapsuiStyleFactory.DrawingOrder(TerrainKind.OpenCanopyForest),
                CanopyRasterizer.Create(measuredForests, extent, metresPerPixel, cancellationToken)));
        }
        // Dissolve duplicate/overlapping OSM linework before drawing. A single
        // bed pass followed by inserts prevents later segments covering dashes.
        foreach (IGrouping<TerrainKind, MapFeature> group in features.Where(feature => feature.Kind is
            TerrainKind.Railway or TerrainKind.RailwayBridge or TerrainKind.RailwayTunnel).GroupBy(feature => feature.Kind))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry network = NetTopologySuite.Operation.Union.UnaryUnionOp.Union(
                group.Select(feature => transform.Transform(reader.Read(feature.Wkb))).ToArray());
            NetTopologySuite.Operation.Linemerge.LineMerger merger = new();
            merger.Add(network);
            GeometryFeature railway = new(new GeometryFactory().BuildGeometry(merger.GetMergedLineStrings().Cast<Geometry>().ToArray()));
            foreach (IStyle style in MapsuiStyleFactory.ForTerrain(group.Key, metresPerPixel))
            {
                railway.Styles.Add(style);
            }
            terrain.Add((MapsuiStyleFactory.DrawingOrder(group.Key), railway));
        }
        if (metresPerPixel <= MapsuiStyleFactory.DetailedBridgeMaxResolution)
        {
            foreach (MapFeature bridge in features.Where(feature =>
                feature.Kind == TerrainKind.BridgeCandidate && feature.WaterCrossingWkb is not null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.Read(bridge.Wkb) is LineString deck
                    && reader.Read(bridge.WaterCrossingWkb!) is LineString passage
                    && passage.Covers(deck))
                {
                    Geometry approaches = passage.Difference(deck);
                    if (!approaches.IsEmpty)
                    {
                        GeometryFeature feature = new(transform.Transform(approaches));
                        feature.Styles.Add(MapsuiStyleFactory.BridgeApproach());
                        terrain.Add((MapsuiStyleFactory.DrawingOrder(TerrainKind.Road), feature));
                    }
                }
            }
        }

        if (trails is { Count: > 0 })
        {
            // Stable ordering places the dashes above cutlines but below roads and crossing symbols.
            IReadOnlyList<IStyle> styles = MapsuiStyleFactory.Trail();
            foreach (MapTrail trail in trails)
            {
                cancellationToken.ThrowIfCancellationRequested();
                GeometryFeature feature = new(transform.Transform(reader.Read(trail.Wkb)));
                foreach (IStyle style in styles)
                {
                    feature.Styles.Add(style);
                }
                terrain.Add((MapsuiStyleFactory.TrailDrawingOrder, feature));
            }
        }

        IFeature[] preparedTerrain = terrain.OrderBy(item => item.Order)
            .Select(item => item.Feature).ToArray();
        return includeAnnotations && metresPerPixel <= MapsuiStyleFactory.CrossingSymbolMaxResolution
            ? preparedTerrain.Concat(PrepareAnnotations(features, cancellationToken, annotationResolution: metresPerPixel > 0 ? metresPerPixel : null)).ToArray()
            : preparedTerrain;
    }

    internal static IFeature[] PrepareAnnotations(
        IReadOnlyList<MapFeature> features, CancellationToken cancellationToken, DataPackageInfo? package = null,
        IReadOnlyList<MetroStation>? stations = null, MRect? annotationExtent = null, double? annotationResolution = null)
    {
        MapFeature[] unique = features.DistinctBy(feature => feature.Id).OrderBy(feature => feature.Id).ToArray();
        List<IFeature> annotations = [.. CityMapAnnotations.Stations(stations ?? []),
            .. PrepareUnderpassMarkers(unique, cancellationToken)];
        WKBReader reader = new();
        MercatorTransformer transform = new();
        foreach (MapFeature bridge in unique.Where(feature => feature.Kind == TerrainKind.BridgeCandidate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry geometry = transform.Transform(reader.Read(bridge.Wkb));
            Point anchor = geometry is LineString or MultiLineString
                ? new Point(new LengthIndexedLine(geometry).ExtractPoint(geometry.Length / 2))
                : geometry.InteriorPoint;
            GeometryFeature label = new(anchor);
            label[MapAnnotationLayer.LabelKeyField] = $"bridge/{bridge.Id.ToString(CultureInfo.InvariantCulture)}";
            label.Styles.Add(MapsuiStyleFactory.MapLabel("Мост", new Color(77, 91, 99),
                new Brush(MapsuiStyleFactory.MapBackground), new Offset(0, 16), MapsuiStyleFactory.CrossingSymbolMaxResolution));
            annotations.Add(label);
        }
        foreach (MapFeature gas in unique.Where(feature => feature.Kind == TerrainKind.GasPipelineCrossingCandidate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Geometry geometry = transform.Transform(reader.Read(gas.Wkb));
            Point anchor = geometry is LineString or MultiLineString
                ? new Point(new LengthIndexedLine(geometry).ExtractPoint(geometry.Length / 2))
                : geometry.InteriorPoint;
            GeometryFeature marker = new(anchor);
            marker[MapAnnotationLayer.SymbolKeyField] = $"gas/{gas.Id.ToString(CultureInfo.InvariantCulture)}";
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Image,
                BitmapId = GasLabelSymbol.BitmapId,
                RotateWithMap = true,
                MaxVisible = MapsuiStyleFactory.CrossingSymbolMaxResolution
            });
            annotations.Add(marker);
        }
        foreach (MapFeature settlement in unique.Where(feature => feature.Kind == TerrainKind.Settlement
            && !string.IsNullOrWhiteSpace(feature.Name)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            GeometryFeature label = new(transform.Transform(reader.Read(settlement.Wkb)).Centroid);
            label[MapAnnotationLayer.LabelKeyField] = $"settlement/{settlement.Id.ToString(CultureInfo.InvariantCulture)}";
            label.Styles.Add(MapsuiStyleFactory.MapLabel(settlement.Name,
                new Color(57, 70, 61), new Brush(new Color(255, 255, 255, 180)),
                new Offset(0, 0), double.MaxValue));
            annotations.Add(label);
        }
        annotations.AddRange(CityMapAnnotations.Streets(unique, cancellationToken, annotationExtent, annotationResolution));
        annotations.AddRange(ForestMapLabels.Prepare(unique, package, cancellationToken));
        for (int index = 0; index < annotations.Count; index++)
        {
            annotations[index][MapAnnotationLayer.OrderField] = index;
        }
        return annotations.ToArray();
    }

    internal static IFeature[] PrepareUnderpassMarkers(
        IReadOnlyList<MapFeature> features,
        CancellationToken cancellationToken)
    {
        WKBReader reader = new();
        MercatorTransformer transform = new();
        Dictionary<long, NetTopologySuite.Geometries.Geometry> roads = features
            .Where(feature => feature.Kind == TerrainKind.Road)
            .ToDictionary(feature => feature.Id, feature => transform.Transform(reader.Read(feature.Wkb)));
        HashSet<(long Network, long Node)> markedNodes = [];
        HashSet<long> labelledNetworks = [];
        return features
            .Where(feature => feature.Kind == TerrainKind.PedestrianUnderpassCandidate)
            .SelectMany(feature =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                NetTopologySuite.Geometries.Geometry source = transform.Transform(reader.Read(feature.Wkb));
                NetTopologySuite.Geometries.Geometry span = DisplayUnderpassSpan(feature, source, roads);
                return EntranceMarkers(feature, span, markedNodes, labelledNetworks);
            })
            .ToArray();
    }

    private static IEnumerable<IFeature> EntranceMarkers(MapFeature feature,
        NetTopologySuite.Geometries.Geometry geometry, HashSet<(long Network, long Node)> markedNodes,
        HashSet<long> labelledNetworks)
    {
        if (feature.UnderpassTopology is not { } topology)
        {
            yield return CreateUnderpassMarker(geometry, feature.Id);
            yield break;
        }
        Coordinate[] coordinates = geometry.Coordinates;
        for (int i = 0; i < topology.NodeIds.Count; i++)
        {
            long node = topology.NodeIds[i];
            if (!topology.EntranceNodeIds.Contains(node) || !markedNodes.Add((topology.NetworkId, node)))
            {
                continue;
            }
            GeometryFeature marker = CreateUnderpassMarker(new Point(coordinates[i]), topology.NetworkId);
            if (!labelledNetworks.Add(topology.NetworkId))
            {
                foreach (LabelStyle label in marker.Styles.OfType<LabelStyle>().ToArray())
                {
                    marker.Styles.Remove(label);
                }
            }
            yield return marker;
        }
    }

    private static GeometryFeature CreateUnderpassMarker(NetTopologySuite.Geometries.Geometry geometry, long networkId)
    {
        GeometryFeature marker = new(geometry.Centroid);
        marker[MapAnnotationLayer.LabelKeyField] = $"underpass/{networkId.ToString(CultureInfo.InvariantCulture)}";
        marker[MapAnnotationLayer.CacheAnchorField] = true;
        marker.Styles.Add(new SymbolStyle
        {
            SymbolType = SymbolType.Image,
            BitmapId = UnderpassSymbolId.Value,
            RotateWithMap = false,
            SymbolScale = 0.75,
            MaxVisible = MapsuiStyleFactory.CrossingSymbolMaxResolution
        });
        marker.Styles.Add(MapsuiStyleFactory.MapLabel("Подземный переход", Color.White,
            new Brush(new Color(26, 111, 210)), new Offset(0, 20), MapsuiStyleFactory.UnderpassLabelMaxResolution));
        return marker;
    }

    private static NetTopologySuite.Geometries.Geometry DisplayUnderpassSpan(
        MapFeature candidate,
        NetTopologySuite.Geometries.Geometry source,
        Dictionary<long, NetTopologySuite.Geometries.Geometry> roads)
    {
        if (candidate.UnderpassTopology is not null || source is not LineString line || candidate.UnderpassRoadIds is null)
        {
            return source;
        }

        foreach (long roadId in candidate.UnderpassRoadIds)
        {
            if (!roads.TryGetValue(roadId, out NetTopologySuite.Geometries.Geometry? road))
            {
                continue;
            }

            NetTopologySuite.Geometries.Geometry contact = line.Intersection(road);
            if (contact is not Point point)
            {
                continue;
            }

            LengthIndexedLine indexed = new(line);
            double index = indexed.Project(point.Coordinate);
            double start = Math.Max(indexed.StartIndex, index - UnderpassDisplayHalfLengthMetres);
            double end = Math.Min(indexed.EndIndex, index + UnderpassDisplayHalfLengthMetres);
            return indexed.ExtractLine(start, end);
        }

        return source;
    }

    public void SetPoints(IReadOnlyList<WaypointRow> points)
    {
        _waypoints = points.ToArray();
        _annotations.SetWaypoints(_waypoints.Select(point => Project(point.Coordinate)).Select(c => new MPoint(c.X, c.Y)));
        RenderPoints(_waypoints);
    }

    public void SetRouteVertices(IReadOnlyList<RouteVertexRow> vertices, bool showAll = false)
    {
        // Every numbered route vertex must be represented on the map, including
        // straight bridge entry/exit points. Only user waypoints are drawn separately.
        RouteVertexRow? primarySelection = vertices.FirstOrDefault(vertex =>
            vertex.IsSelected && vertex.Kind == RouteVertexKind.UserWaypoint);
        RenderPoints(_waypoints.Select(point => point with
        {
            IsSelected = primarySelection is null ? point.IsSelected
                : primarySelection.LegIndex > 0 ? point.Number == primarySelection.LegIndex
                : point.Coordinate.DistanceTo(primarySelection.Coordinate) < 1
        }).ToArray());
        _vertices = vertices.Where(vertex => vertex.Kind != RouteVertexKind.UserWaypoint).ToArray();
        _vertexVisibility.Clear();
        Dictionary<int, Coordinate> positions = vertices.ToDictionary(vertex => vertex.Number, vertex => Project(vertex.Coordinate));
        foreach (IGrouping<int, RouteVertexRow> leg in _vertices.GroupBy(vertex => vertex.LegIndex))
        {
            double threshold = showAll || leg.Any(vertex => vertex.IsSelected)
                ? double.MaxValue
                : leg.Select(vertex => positions.Where(other => other.Key != vertex.Number)
                    .Select(other => positions[vertex.Number].Distance(other.Value))
                    .DefaultIfEmpty(double.MaxValue).Min() / ChildMarkerSpacingPixels).Min();
            foreach (RouteVertexRow vertex in leg)
            {
                _vertexVisibility[vertex.Number] = !vertex.IsChild ? double.MaxValue : threshold;
            }
        }
        _routeVertices.Features = _vertices.OrderBy(vertex => vertex.IsSelected ? 1 : 0).Select(vertex =>
        {
            var feature = new GeometryFeature(new Point(Project(vertex.Coordinate)));
            // The label is a feature attribute: tests and all Mapsui renderers read
            // the same user-visible text instead of the internal selection number.
            feature["vertex_label"] = vertex.DisplayLabel;
            Color markerColor = vertex.IsSelected ? new Color(26, 111, 210) : new Color(112, 74, 161);
            feature.Styles.Add(new SymbolStyle
            {
                Fill = new Brush(markerColor),
                Outline = new Pen(Color.White, vertex.IsSelected ? 3 : 2),
                MaxVisible = _vertexVisibility[vertex.Number],
                SymbolScale = Math.Max(1.1, vertex.DisplayLabel.Length * 0.25),
                SymbolType = SymbolType.Ellipse
            });
            feature.Styles.Add(new LabelStyle
            {
                LabelColumn = "vertex_label",
                MaxVisible = _vertexVisibility[vertex.Number],
                Font = new Mapsui.Styles.Font { Size = 12 },
                ForeColor = Color.White,
                BackColor = null,
                CollisionDetection = false,
                HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center
            });
            return (IFeature)feature;
        }).ToArray();
        _routeVertices.DataHasChanged();
        _control.RefreshGraphics();
    }

    private void RenderPoints(IReadOnlyList<WaypointRow> points)
    {
        _points.Features = points.Select(p =>
        {
            var feature = new GeometryFeature(new Point(Project(p.Coordinate)));
            feature.Styles.Add(
                new SymbolStyle
                {
                    Fill = new Brush(p.IsSelected ? new Color(26, 111, 210) : new Color(21, 109, 85)),
                    Outline = new Pen(Color.White, 2),
                    SymbolScale = 0.8
                });
            feature.Styles.Add(
                new LabelStyle
                {
                    Text = p.Number.ToString(CultureInfo.InvariantCulture),
                    ForeColor = Color.White,
                    BackColor = null,
                    CollisionDetection = false,
                    HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                    VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center
                });
            return (IFeature)feature;
        }).ToArray();
        _points.DataHasChanged();
        _control.RefreshGraphics();
    }

    public void SetRoutes(IReadOnlyList<RouteAlternative> routes, Guid? selectedId)
    {
        // Render only the active alternative so overlapping lines do not obscure its style.
        RouteAlternative? selected = routes.FirstOrDefault(route => route.Id == selectedId);
        _annotations.SetConceptualRoute(selected);
        if (selected is null)
        {
            _routes.Features = Array.Empty<IFeature>();
            _routeExtentShown = false;
        }
        else
        {
            _routes.Features = RouteFeatures(selected).ToArray();
        }

        _routes.DataHasChanged();
        if (selected is not null && !_routeExtentShown)
        {
            // Fit all alternatives once per calculation; keep a stable camera while comparing them.
            Coordinate[] coordinates = routes.SelectMany(route => route.Geometry).Select(Project).ToArray();
            double west = coordinates.Min(point => point.X);
            double east = coordinates.Max(point => point.X);
            double south = coordinates.Min(point => point.Y);
            double north = coordinates.Max(point => point.Y);
            // Leave the mast sign and waypoint pins distinguishable on a short phone route.
            double span = Math.Max(east - west, north - south);
            double padding = selected.ConceptualCrossings is { Count: 1 }
                ? Math.Max(4, span * 0.05) : Math.Max(selected.IsConceptual ? 12 : 100, span * 0.15);
            _routeExtentShown = true;
            _cameraWasUsed = true;
            _control.Map.Navigator.ZoomToBox(new MRect(west - padding, south - padding, east + padding, north + padding));
        }
        _control.RefreshGraphics();
    }

    private static IEnumerable<IFeature> RouteFeatures(RouteAlternative route)
    {
        LineString line = new(route.Geometry.Select(Project).ToArray());
        if (!route.IsConceptual)
        {
            yield return StyledRoute(line, route.Id, overhead: false);
            yield break;
        }

        LengthIndexedLine indexed = new(line);
        // Convert ground metres to the projected map units at each crossing.
        var spans = route.ConceptualCrossings!.Select(crossing =>
        {
            double center = indexed.Project(Project(crossing.Location));
            double halfLength = OverheadDisplayHalfLengthMetres
                / Math.Cos(crossing.Location.Latitude * Math.PI / 180);
            return new { Start = Math.Max(0, center - halfLength), End = Math.Min(line.Length, center + halfLength) };
        }).OrderBy(span => span.Start).ToArray();

        double cursor = 0;
        int index = 0;
        while (index < spans.Length)
        {
            double start = spans[index].Start;
            double end = spans[index].End;
            // Nearby contacts can share a display span; never draw overlapping blue strokes.
            while (index + 1 < spans.Length && spans[index + 1].Start <= end)
            {
                end = Math.Max(end, spans[++index].End);
            }
            if (start > cursor)
            {
                yield return StyledRoute(indexed.ExtractLine(cursor, start), route.Id, overhead: false);
            }
            if (end > start)
            {
                yield return StyledRoute(indexed.ExtractLine(start, end), route.Id, overhead: true);
            }
            cursor = end;
            index++;
        }
        if (cursor < line.Length)
        {
            yield return StyledRoute(indexed.ExtractLine(cursor, line.Length), route.Id, overhead: false);
        }
    }

    private static GeometryFeature StyledRoute(NetTopologySuite.Geometries.Geometry geometry, Guid routeId, bool overhead)
    {
        GeometryFeature feature = new(geometry);
        feature["route_id"] = routeId.ToString();
        feature.Styles.Add(new VectorStyle
        {
            Line = overhead ? new Pen(new Color(101, 64, 127), 5) { PenStyle = PenStyle.Dash }
                : new Pen(new Color(26, 111, 210), 6)
        });
        return feature;
    }

    public void FitCrossingRoute(RouteAlternative route, double coveredTop)
    {
        Viewport viewport = _control.Map.Navigator.Viewport;
        const double markerMargin = 28;
        double height = viewport.Height - coveredTop;
        if (viewport.Width <= markerMargin * 2 || height <= markerMargin * 2)
        {
            return;
        }
        // Measure in screen axes so the same fit works with a rotated map.
        MPoint[] points = route.Geometry.Select(Project).Select(p => viewport.WorldToScreen(p.X, p.Y)).ToArray();
        MRect box = new(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
        double scale = Math.Max(box.Width / (viewport.Width - 2 * markerMargin), box.Height / (height - 2 * markerMargin));
        if (scale <= 0)
        {
            return;
        }
        MPoint middle = viewport.ScreenToWorld(box.Centroid.X, box.Centroid.Y);
        Viewport centered = viewport with { CenterX = middle.X, CenterY = middle.Y, Resolution = viewport.Resolution * scale };
        MPoint camera = centered.ScreenToWorld(viewport.Width / 2, height / 2);
        _control.Map.Navigator.CenterOnAndZoomTo(camera, centered.Resolution);
        _control.RefreshGraphics();
    }

    public void SetElevationCursor(GeoCoordinate? coordinate)
    {
        if (coordinate is { } sample)
        {
            GeometryFeature marker = new(new Point(Project(sample)));
            marker.Styles.Add(new SymbolStyle
            {
                SymbolType = SymbolType.Ellipse,
                SymbolScale = 0.72,
                Fill = new Brush(new Color(168, 82, 19)),
                Outline = new Pen(Color.White, 2)
            });
            _elevationCursor.Features = [marker];
        }
        else
        {
            _elevationCursor.Features = [];
        }
        _elevationCursor.DataHasChanged();
        _control.RefreshGraphics();
    }

    public void SetProgress(RouteProgressState? progress)
    {
        _progress.Features = progress?.CoveredGeometry
            .Where(geometry => geometry.Count >= 2)
            .Select(geometry =>
            {
                GeometryFeature feature = new(new LineString(geometry.Select(Project).ToArray()));
                feature.Styles.Add(new VectorStyle
                {
                    Line = new Pen(new Color(38, 166, 91), 7)
                    {
                        PenStrokeCap = PenStrokeCap.Round
                    }
                });
                return (IFeature)feature;
            })
            .ToArray() ?? [];
        _progress.DataHasChanged();
        _control.RefreshGraphics();
    }

    public void SetLocation(
        LocationMeasurement? location,
        HeadingMeasurement? heading,
        bool isInsideCoverage)
    {
        _lastLocation = location;
        _lastHeading = heading;
        _lastLocationInsideCoverage = isInsideCoverage;
        RenderLocation(isInsideCoverage);
    }

    private void RenderLocation(bool isInsideCoverage)
    {
        LocationMeasurement? location = _lastLocation;
        if (location is null)
        {
            _location.Features = Array.Empty<IFeature>();
            _location.DataHasChanged();
            _control.RefreshGraphics();
            return;
        }

        List<IFeature> features = [];
        Coordinate center = Project(location.Coordinate);
        if (double.IsFinite(location.AccuracyMetres) && location.AccuracyMetres > 0)
        {
            GeometryFeature accuracy = new(CreateCircle(center, location.AccuracyMetres));
            accuracy.Styles.Add(new VectorStyle
            {
                Fill = new Brush(new Color(32, 112, 220, isInsideCoverage ? (byte)55 : (byte)35)),
                Outline = new Pen(new Color(32, 112, 220, 110), 1)
            });
            features.Add(accuracy);
        }

        if (_lastHeading is { IsReliable: true } reliable)
        {
            double radius = Math.Max(location.AccuracyMetres * 1.8, 45);
            // The sector is world geometry. Mapsui applies viewport rotation when
            // rendering it, just as it does for the route and the north direction.
            GeometryFeature sector = new(CreateHeadingSector(center, reliable.Degrees, radius));
            sector.Styles.Add(new VectorStyle
            {
                Fill = new Brush(new Color(32, 112, 220, 70)),
                Outline = null
            });
            features.Add(sector);
        }

        GeometryFeature marker = new(new Point(center));
        marker.Styles.Add(new SymbolStyle
        {
            Fill = new Brush(new Color(32, 112, 220)),
            Outline = new Pen(Color.White, 2),
            SymbolScale = 1.1
        });
        features.Add(marker);
        _location.Features = features;
        _location.DataHasChanged();
        if (_following)
        {
            CenterOnLocation();
        }

        _control.RefreshGraphics();
    }

    public void SetRoadContacts(IReadOnlyList<RouteRoadContact> contacts)
    {
        List<IFeature> features = [];
        foreach (RouteRoadContact contact in contacts)
        {
            Geometry geometry = contact.Kind == RoadContactKind.Crossing
                ? new Point(Project(contact.Geometry[0]))
                : new LineString(contact.Geometry.Select(Project).ToArray());
            var feature = new GeometryFeature(geometry);
            feature["road_id"] = contact.RoadId;
            feature["contact_kind"] = contact.Kind.ToString();
            if (contact.Kind == RoadContactKind.Crossing)
            {
                feature.Styles.Add(new SymbolStyle
                {
                    Fill = new Brush(new Color(224, 122, 27)),
                    Outline = new Pen(Color.White, 2),
                    SymbolScale = 1.4
                });
            }
            else
            {
                feature.Styles.Add(new VectorStyle { Line = new Pen(Color.White, 12) });
                feature.Styles.Add(new VectorStyle { Line = new Pen(new Color(155, 64, 145), 8) });
            }
            features.Add(feature);
        }
        _roadContacts.Features = features;
        _roadContacts.DataHasChanged();
        _control.RefreshGraphics();
    }

    public void SetAddMode(bool enabled) => _pointerInteraction.SetAddMode(enabled);

    public void ZoomIn()
    {
        UserUsedCamera();
        _control.Map.Navigator.ZoomIn();
    }

    public void ZoomOut()
    {
        UserUsedCamera();
        _control.Map.Navigator.ZoomOut();
    }

    public void ResetNorth()
    {
        UserUsedCamera();
        SetRotation(0);
    }

    public void CenterOnLocation()
    {
        if (_lastLocation is not { } location)
        {
            return;
        }

        _following = true;
        _cameraWasUsed = true;
        Coordinate point = Project(location.Coordinate);
        _control.Map.Navigator.CenterOn(new MPoint(point.X, point.Y));
        _control.RefreshGraphics();
    }

    private void SetRotation(double rotation)
    {
        _control.Map.Navigator.RotateTo(rotation, 0);
        RenderLocation(_lastLocationInsideCoverage);
        // Navigator updates its state immediately, but Avalonia may retain the previous
        // raster frame until the next pointer event unless graphics are invalidated.
        _control.RefreshGraphics();
        _control.ForceUpdate();
    }

    private Avalonia.Point ToScreen(GeoCoordinate coordinate)
    {
        Coordinate world = Project(coordinate);
        MPoint screen = _control.Map.Navigator.Viewport.WorldToScreen(world.X, world.Y);
        return new Avalonia.Point(screen.X, screen.Y);
    }

    private GeoCoordinate ToGeo(Avalonia.Point p)
    {
        MPoint world = _control.Map.Navigator.Viewport.ScreenToWorld(p.X, p.Y);
        (double lon, double lat) = SphericalMercator.ToLonLat(world.X, world.Y);
        return new(lat, lon);
    }

    private void UserUsedCamera()
    {
        bool wasFollowing = _following;
        _cameraWasUsed = true;
        _following = false;
        if (wasFollowing)
        {
            ManualCameraUsed?.Invoke();
        }
    }

    private static Polygon CreateCircle(Coordinate center, double radius)
    {
        Coordinate[] points = Enumerable.Range(0, 33)
            .Select(index =>
            {
                double angle = index * Math.PI * 2 / 32;
                return new Coordinate(center.X + Math.Cos(angle) * radius,
                    center.Y + Math.Sin(angle) * radius);
            })
            .ToArray();
        return new GeometryFactory().CreatePolygon(points);
    }

    private static Polygon CreateHeadingSector(Coordinate center, double headingDegrees, double radius)
    {
        List<Coordinate> points = [center];
        for (int index = -6; index <= 6; index++)
        {
            double angle = (headingDegrees + index * 5) * Math.PI / 180;
            points.Add(new Coordinate(
                center.X + Math.Sin(angle) * radius,
                center.Y + Math.Cos(angle) * radius));
        }

        points.Add(center);
        return new GeometryFactory().CreatePolygon(points.ToArray());
    }

    private void OnViewportChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => OnViewportChanged(sender, e));
            return;
        }
        Viewport viewport = _control.Map.Navigator.Viewport;
        if (!_initialized || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return;
        }

        // Mapsui's custom draw operation reads the live viewport on the render
        // thread. Mark the whole map dirty in the same UI turn as its overlays.
        // waiting for Mapsui's timer can repaint only a top overlay rectangle
        // at the new angle while the rest of the saved frame keeps the old one.
        _control.InvalidateVisual();
        MPoint screenCenter = viewport.WorldToScreen(viewport.CenterX, viewport.CenterY);
        MPoint screenNorth = viewport.WorldToScreen(
            viewport.CenterX,
            viewport.CenterY + Math.Max(viewport.Resolution * 10, 0.01));
        double northAngle = Math.Atan2(
            screenNorth.Y - screenCenter.Y,
            screenNorth.X - screenCenter.X) * 180 / Math.PI + 90;
        _northIndicatorRotationChanged.OnNext(northAngle);
        NorthIndicatorRotationChanged?.Invoke(northAngle);

        if (MapViewportState.TryCreate(
                viewport.CenterX,
                viewport.CenterY,
                viewport.Resolution,
                viewport.Rotation,
                out MapViewportState? state)
            && state is { } validState)
        {
            CurrentViewportState = validState;
            _viewportStateChanged.OnNext(validState);
        }

        if (_tiledBase is not null)
        {
            return;
        }

        if (!RequiresMapDataReload(viewport))
        {
            return;
        }

        _lastMapDataViewport = viewport;

        GeoCoordinate[] corners = new[]
        {
            ToGeo(new(0, 0)),
            ToGeo(new(viewport.Width, 0)),
            ToGeo(new(0, viewport.Height)),
            ToGeo(new(viewport.Width, viewport.Height))
        };
        GeoBounds bounds = new(
                corners.Min(p => p.Longitude),
                corners.Min(p => p.Latitude),
                corners.Max(p => p.Longitude),
                corners.Max(p => p.Latitude));
        _viewportChanged.OnNext((bounds, viewport.Resolution));
        ViewportChanged?.Invoke(bounds, viewport.Resolution);
    }

    private bool RequiresMapDataReload(Viewport viewport)
    {
        if (_lastMapDataViewport is not { } previous)
        {
            return true;
        }

        double resolutionRatio = Math.Max(
            viewport.Resolution / previous.Resolution,
            previous.Resolution / viewport.Resolution);
        if (resolutionRatio >= MapReloadResolutionRatio
            || viewport.Width != previous.Width
            || viewport.Height != previous.Height)
        {
            return true;
        }

        double horizontalThreshold = viewport.Width * viewport.Resolution * MapReloadDistanceViewportFraction;
        double verticalThreshold = viewport.Height * viewport.Resolution * MapReloadDistanceViewportFraction;
        return Math.Abs(viewport.CenterX - previous.CenterX) >= horizontalThreshold
            || Math.Abs(viewport.CenterY - previous.CenterY) >= verticalThreshold;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _searchFocusFailed.OnCompleted();
        _searchFocusFailed.Dispose();
        _viewportChanged.OnCompleted();
        _pointAdded.OnCompleted();
        _pointMoved.OnCompleted();
        _waypointSelected.OnCompleted();
        _northIndicatorRotationChanged.OnCompleted();
        _routeVertexSelected.OnCompleted();
        _viewportStateChanged.OnCompleted();
        _roadTapped.OnCompleted();
        _featurePreparation.Cancel();
        _featurePreparation.Dispose();
        _tiledBase?.AbortFetch();
        _tiledBase?.Dispose();
        _control.SizeChanged -= OnMapSizeChanged;
        _control.RemoveHandler(InputElement.PointerWheelChangedEvent, WheelChanged);
        _control.RemoveHandler(Avalonia.Input.InputElement.PointerPressedEvent, _pointerInteraction.Pressed);
        _control.RemoveHandler(Avalonia.Input.InputElement.PointerMovedEvent, _pointerInteraction.Moved);
        _control.RemoveHandler(Avalonia.Input.InputElement.PointerReleasedEvent, _pointerInteraction.Released);
        _control.Map.Navigator.ViewportChanged -= OnViewportChanged;
        _control.PointerCaptureLost -= _pointerInteraction.CaptureLost;
        _control.Map.Navigator.PanLock = false;
        _control.Map.Dispose();
        _viewportChanged.Dispose();
        _pointAdded.Dispose();
        _pointMoved.Dispose();
        _waypointSelected.Dispose();
        _northIndicatorRotationChanged.Dispose();
        _routeVertexSelected.Dispose();
        _viewportStateChanged.Dispose();
        _roadTapped.Dispose();
    }

}
