using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;

namespace CableRoutePlanner.UI.MapAdapters;

public interface IMapAdapter : IDisposable
{
    IObservable<(GeoBounds Bounds, double Resolution)> ViewportChangedStream { get; }
    IObservable<GeoCoordinate> PointAddedStream { get; }
    IObservable<(Guid Id, GeoCoordinate Coordinate)> PointMovedStream { get; }
    IObservable<Guid> WaypointSelectedStream { get; }
    IObservable<double> NorthIndicatorRotationChangedStream { get; }
    IObservable<int> RouteVertexSelectedStream { get; }
    IObservable<MapViewportState> ViewportStateChangedStream { get; }
    IObservable<(GeoCoordinate Coordinate, double Resolution)> RoadTappedStream { get; }

    Task<MapFeature?> FindRoadAsync(GeoCoordinate coordinate, double resolution, CancellationToken cancellationToken);

    IObservable<PlaceSearchResult> SearchFocusFailedStream =>
        System.Reactive.Linq.Observable.Empty<PlaceSearchResult>();

    MapViewportState? CurrentViewportState { get; }

    bool IsFollowing { get; }

    event Action<GeoBounds, double>? ViewportChanged;

    event Action<GeoCoordinate>? PointAdded;

    event Action<Guid, GeoCoordinate>? PointMoved;

    event Action<Guid>? WaypointSelected;

    event Action<double>? NorthIndicatorRotationChanged;

    event Action<int>? RouteVertexSelected;

    event Action? ManualCameraUsed;

    void InitializeViewport(MapViewportState? restoredState = null);

    Task SetFeaturesAsync(IReadOnlyList<MapFeature> features);


    void SetPoints(IReadOnlyList<WaypointRow> points);

    void SetRouteVertices(IReadOnlyList<RouteVertexRow> vertices, bool showAll = false);

    void SetRoutes(IReadOnlyList<RouteAlternative> routes, Guid? selectedId);

    void FitCrossingRoute(RouteAlternative route, double coveredTop);

    void SetElevationCursor(GeoCoordinate? coordinate);

    void SetSearchResult(PlaceSearchResult? result) { }

    void SetProgress(RouteProgressState? progress);

    void SetLocation(LocationMeasurement? location, HeadingMeasurement? heading, bool isInsideCoverage);

    void SetRoadContacts(IReadOnlyList<RouteRoadContact> contacts);

    void SetSatelliteVisible(bool visible);

    void SetAddMode(bool enabled);

    void ZoomIn();

    void ZoomOut();

    void ResetNorth();

    void CenterOnLocation();
}
