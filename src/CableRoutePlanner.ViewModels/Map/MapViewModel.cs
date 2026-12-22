using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reflection;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed record WaypointRow(Guid Id, int Number, GeoCoordinate Coordinate, bool IsSelected = false)
{
    public string Display => Coordinate.ToString();
}

public enum RouteVertexKind
{
    Endpoint,
    UserWaypoint,
    Transition,
    Turn
}

public sealed record RouteVertexRow(
    int Number,
    GeoCoordinate Coordinate,
    RouteVertexKind Kind = RouteVertexKind.Turn,
    bool IsSelected = false,
    int LegIndex = 0,
    int LegSubIndex = 0,
    bool HasChildren = false,
    bool IsExpanded = false)
{
    public string Display => Coordinate.ToString();

    public bool IsChild => LegSubIndex > 0;

    public string ExpansionText => IsExpanded ? "▾" : "▸";

    public string KindText => Kind == RouteVertexKind.Transition ? "Мост" : "";

    // Number stays an internal, unique selection key; DisplayLabel is the
    // stable, human-readable position between user waypoints.
    public string DisplayLabel => LegIndex == 0
        ? Number.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : LegSubIndex == 0
            ? LegIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{LegIndex}.{LegSubIndex}");
}

public sealed record WaypointReorder(Guid PointId, int TargetIndex);

public sealed record RouteChoice(Guid Id, string Name, string LengthText, bool IsSelected,
    string ForestText = "", string FieldText = "", string BridgesText = "", string GasText = "",
    string CrossingsText = "", string BuiltUpText = "")
{
    public bool HasForest => ForestText.Length > 0;
    public bool HasField => FieldText.Length > 0;
    public bool HasBridges => BridgesText.Length > 0;
    public bool HasCrossings => CrossingsText.Length > 0;
    public bool HasBuiltUp => BuiltUpText.Length > 0;
    public bool HasGas => GasText.Length > 0;
}

public sealed class MapViewModel : ReactiveObject, IRoutableViewModel, IDisposable
{
    private readonly IPlanningSession _session;

    private readonly IMapAreaLoader _mapLoader;

    private readonly WaypointListProjection _pointRows = new();

    private readonly IRouteCalculationService _calculations;

    private readonly IClipboardService _clipboard;

    private readonly ITrackingViewModel? _tracking;

    private readonly RouteVerticesTreeViewModel _routeVertices;

    private readonly CompositeDisposable _lifetime = new();

    private readonly ObservableAsPropertyHelper<bool> _canBuild;

    private bool _disposed;

    private RoutingOptions _resultOptions = new();
    private readonly ISavedRouteStore? _savedRoutes;
    private IReadOnlyList<Waypoint> _resultPoints = [];
    private long _openedVersion;
    private bool _pendingRouteOpen;
    private readonly ISettingsStore? _settings;
    private RoutingOptions? _documentOptions;
    private string? _documentDescription;
    private RouteResultOrigin? _resultOrigin;
    public RouteFilesViewModel Files { get; }

    [Reactive] public string RouteName { get; set; } = "";
    [Reactive] public bool IsSavePromptOpen { get; private set; }
    [Reactive] public string SaveStatus { get; private set; } = "";
    [Reactive] public int OpenedRouteVersion { get; private set; }
    public ReactiveCommand<Unit, Unit> BeginSaveRoute { get; private set; }
    public ReactiveCommand<Unit, Unit> SaveRoute { get; private set; }
    public ReactiveCommand<Unit, Unit> CancelSaveRoute { get; private set; }

    private WaypointRow? _selectedPoint;
    private MapViewportState? _viewportState;
    public string UrlPathSegment => "Карта";

    public IScreen HostScreen { get; }

    public ObservableCollection<WaypointRow> Points => _pointRows.Points;

    public ObservableCollection<RouteAlternative> Alternatives { get; } = [];

    public ObservableCollection<RouteChoice> RouteChoices { get; } = [];

    public ObservableCollection<RouteVertexRow> RouteVertices => _routeVertices.RouteVertices;

    public ObservableCollection<RouteVertexRow> VisibleRouteVertices => _routeVertices.VisibleRouteVertices;

    public ReactiveCommand<int, Unit> ToggleRouteLeg => _routeVertices.ToggleRouteLeg;

    public ReactiveCommand<int, Unit> SelectRouteVertex => _routeVertices.SelectRouteVertex;

    public IReadOnlyList<MapFeature> Features { get; private set; } = Array.Empty<MapFeature>();

    public DataPackageInfo DataInfo => _mapLoader.Info;

    public MapViewportState? ViewportState
    {
        get => _viewportState;
        private set => this.RaiseAndSetIfChanged(ref _viewportState, value);
    }

    public ITrackingViewModel? Tracking => _tracking;

    public PlaceSearchViewModel Search { get; }

    public bool IsLocationSupported => _tracking?.IsLocationSupported == true;

    public bool CanCenterOnLocation => IsLocationSupported
        && _tracking is
        {
            IsLocationEnabled: true, CurrentLocation: not null,
            LocationState:
            {
                IsEnabled: true, SystemLocation: SystemLocationState.Enabled,
                Permission: LocationPermissionState.Fine or LocationPermissionState.Approximate,
                FixState: LocationFixState.Fresh
            }
        };

    public string LocationCoverageStatus => _tracking?.CoverageStatus ?? "";

    public bool HasLocationCoverageWarning => !string.IsNullOrWhiteSpace(LocationCoverageStatus);

    public bool ShowTrackingPanel => IsLocationSupported && HasRoute && SelectedRoute?.IsConceptual == false;

    public WaypointRow? SelectedPoint
    {
        get => _selectedPoint;
        set
        {
            if (value is not null)
            {
                SelectedRouteVertex = null;
            }

            WaypointRow? selected = RowSelection.Apply(Points, value,
                row => row.Id, row => row.IsSelected, (row, isSelected) => row with { IsSelected = isSelected });
            this.RaiseAndSetIfChanged(ref _selectedPoint, selected);
            this.RaisePropertyChanged(nameof(CopyPointText));
        }
    }

    public string CopyPointText => SelectedPoint is { } point ? $"Копировать точку {point.Number}" : "Выберите точку";

    public void UpdateViewportState(MapViewportState? state)
    {
        if (state is null || !state.IsValid)
        {
            return;
        }

        ViewportState = state;
    }

    public RouteVertexRow? SelectedRouteVertex
    {
        get => _routeVertices.SelectedRouteVertex;
        set => _routeVertices.SelectedRouteVertex = value;
    }

    public string CopyRouteVertexText => SelectedRouteVertex is { } vertex
        ? $"Копировать вершину {vertex.DisplayLabel}"
        : "Выберите вершину";

    public ReactiveCommand<Unit, Unit> CopyRouteVertex
    {
        get; private set;
    }

    [Reactive]
    public RouteAlternative? SelectedRoute
    {
        get; set;
    }

    [Reactive]
    public RouteElevationPresentation? Elevation
    {
        get; private set;
    }

    public void SelectElevationSample(RouteElevationPresentation presentation, int? index)
    {
        if (!ReferenceEquals(Elevation, presentation) || presentation.RouteId != SelectedRoute?.Id
            || presentation is not { HasChart: true, Profile: { } profile }
            || presentation.CursorIndex == index
            || (index is { } sample && (sample < 0 || sample >= profile.Samples.Count)))
        {
            return;
        }

        Elevation = presentation with { CursorIndex = index };
    }

    [Reactive]
    public bool IsBusy
    {
        get; private set;
    }

    [Reactive]
    public int MapVersion
    {
        get; private set;
    }

    [Reactive]
    public int PointCount
    {
        get; private set;
    }

    [Reactive]
    public string Status { get; private set; } = "Нажмите на карту, чтобы добавить точку. Перетаскивайте маркеры.";

    [Reactive]
    public string MapStatus { get; private set; } = "";

    private string _roadInformation = "";
    public string RoadInformation
    {
        get => _roadInformation;
        set
        {
            this.RaiseAndSetIfChanged(ref _roadInformation, value);
            this.RaisePropertyChanged(nameof(HasRoadInformation));
        }
    }

    public bool HasRoadInformation => !string.IsNullOrEmpty(RoadInformation);

    [Reactive]
    public string LatitudeText { get; set; } = "";

    [Reactive]
    public string LongitudeText { get; set; } = "";

    [Reactive]
    public bool AddMode { get; set; } = true;

    [Reactive]
    public string MetricsText { get; private set; } = "Выберите точки и постройте маршруты.";

    public bool CanBuild => _canBuild.Value;

    [Reactive]
    public bool ShowRoadContacts { get; set; }

    [Reactive]
    public bool ShowAllRouteVertices { get; set; }

    public bool HasRoute => SelectedRoute is not null;

    public bool HasAlternatives => Alternatives.Count > 1;

    public bool HasMapNotice => !string.IsNullOrEmpty(MapStatus);

    public bool HasMapFooter => HasMapNotice || HasLocationCoverageWarning;

    public ReactiveCommand<GeoCoordinate, Unit> AddPoint
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> AddManual
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> DeletePoint
    {
        get; private set;
    }

    public ReactiveCommand<Guid, Unit> RemovePoint
    {
        get; private set;
    }

    public ReactiveCommand<Guid, Unit> SelectPoint
    {
        get; private set;
    }

    public ReactiveCommand<WaypointReorder, Unit> ReorderPoints
    {
        get; private set;
    }

    public ReactiveCommand<Guid, Unit> ChooseRoute
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> MoveUp
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> MoveDown
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> ClearPoints
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> CopyCoordinates
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> BuildRoutes
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> Cancel
    {
        get; private set;
    }

    public MapViewModel(
        IScreen screen,
        IPlanningSession session,
        IMapAreaLoader mapLoader,
        IRouteCalculationService calculations,
        IClipboardService clipboard,
        ITrackingViewModel? tracking = null,
        ISavedRouteStore? savedRoutes = null,
        PlaceSearchViewModel? placeSearch = null,
        IRouteFileService? routeFiles = null,
        ISettingsStore? settings = null)
    {
        HostScreen = screen;
        _session = session;
        _mapLoader = mapLoader;
        _calculations = calculations;
        _clipboard = clipboard;
        _tracking = tracking;
        _savedRoutes = savedRoutes;
        _settings = settings;
        Search = (placeSearch ?? new PlaceSearchViewModel(tracking: tracking)).DisposeWith(_lifetime);
        _routeVertices = new RouteVerticesTreeViewModel().DisposeWith(_lifetime);
        _canBuild = CreateCanBuildProperty();
        InitializeCommands();
        SetupSubscriptions();
        SubscribeToTracking();
        Files = new RouteFilesViewModel(this, routeFiles, savedRoutes).DisposeWith(_lifetime);
    }

    private ObservableAsPropertyHelper<bool> CreateCanBuildProperty() => this.WhenAnyValue(
            x => x.PointCount,
            x => x.IsBusy,
            (count, busy) => count >= 2 && !busy).ToProperty(this, x => x.CanBuild).DisposeWith(_lifetime);

    [MemberNotNull(
        nameof(AddPoint),
        nameof(AddManual),
        nameof(DeletePoint),
        nameof(RemovePoint),
        nameof(SelectPoint),
        nameof(ReorderPoints),
        nameof(ChooseRoute),
        nameof(MoveUp),
        nameof(MoveDown),
        nameof(ClearPoints),
        nameof(CopyCoordinates),
        nameof(CopyRouteVertex),
        nameof(BuildRoutes),
        nameof(Cancel), nameof(BeginSaveRoute), nameof(SaveRoute), nameof(CancelSaveRoute))]
    private void InitializeCommands()
    {
        IObservable<bool> canSave = this.WhenAnyValue(x => x.HasRoute, x => x.IsBusy,
            (hasRoute, busy) => hasRoute && !busy && _savedRoutes is not null);
        BeginSaveRoute = ReactiveCommand.Create(() =>
        {
            RouteName = "";
            SaveStatus = "";
            IsSavePromptOpen = true;
        }, canSave).DisposeWith(_lifetime);
        SaveRoute = ReactiveCommand.Create(SaveCurrentRoute, canSave).DisposeWith(_lifetime);
        CancelSaveRoute = ReactiveCommand.Create(() => { IsSavePromptOpen = false; }).DisposeWith(_lifetime);
        AddPoint = ReactiveCommand.CreateFromTask<GeoCoordinate>(AddAtAsync).DisposeWith(_lifetime);
        AddManual = ReactiveCommand.CreateFromTask(AddManuallyAsync).DisposeWith(_lifetime);
        RemovePoint = ReactiveCommand.Create<Guid>(id => Change(() => _session.Remove(id))).DisposeWith(_lifetime);
        SelectPoint = ReactiveCommand.Create<Guid>(SelectPointById).DisposeWith(_lifetime);
        DeletePoint = ReactiveCommand.Create(DeleteSelectedPoint).DisposeWith(_lifetime);
        ReorderPoints = ReactiveCommand.CreateFromTask<WaypointReorder>(ReorderByIdAsync).DisposeWith(_lifetime);
        ChooseRoute = ReactiveCommand.Create<Guid>(ChooseRouteById).DisposeWith(_lifetime);
        ClearPoints = ReactiveCommand.Create(() => Change(() =>
        {
            _session.Clear();
            _documentOptions = null;
            _documentDescription = null;
            RouteName = "";
        })).DisposeWith(_lifetime);
        MoveUp = ReactiveCommand.Create(() => Reorder(-1)).DisposeWith(_lifetime);
        MoveDown = ReactiveCommand.Create(() => Reorder(1)).DisposeWith(_lifetime);
        CopyCoordinates = ReactiveCommand.CreateFromTask(CopySelectedCoordinatesAsync,
            this.WhenAnyValue(x => x.SelectedPoint).Select(point => point is not null)).DisposeWith(_lifetime);
        CopyRouteVertex = ReactiveCommand.CreateFromTask(async () =>
        {
            if (SelectedRouteVertex is { } vertex)
            {
                await CopyCoordinateAsync(vertex.Coordinate, vertex.DisplayLabel);
            }
        }, this.WhenAnyValue(x => x.SelectedRouteVertex).Select(vertex => vertex is not null)).DisposeWith(_lifetime);
        BuildRoutes = ReactiveCommand.CreateFromTask(BuildAsync, this.WhenAnyValue(x => x.CanBuild)).DisposeWith(_lifetime);
        BuildRoutes.ThrownExceptions.ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(ReportUnexpectedError).DisposeWith(_lifetime);
        Cancel = ReactiveCommand.Create(() => _calculations.Cancel()).DisposeWith(_lifetime);
    }

    private void SetupSubscriptions()
    {
        this.WhenAnyValue(x => x.MapStatus)
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(HasMapNotice));
                this.RaisePropertyChanged(nameof(HasMapFooter));
            })
            .DisposeWith(_lifetime);
        this.WhenAnyValue(x => x.SelectedRoute)
            .Subscribe(route =>
            {
                Elevation = RouteElevationPresentation.FromRoute(route);
                this.RaisePropertyChanged(nameof(HasRoute));
                this.RaisePropertyChanged(nameof(ShowTrackingPanel));
                _tracking?.SetRoute(route?.IsConceptual == true ? null : route);
                UpdateRoutePresentation(route);
            })
            .DisposeWith(_lifetime);
        _routeVertices.WhenAnyValue(x => x.SelectedRouteVertex)
            .Subscribe(vertex =>
            {
                if (vertex is not null)
                {
                    SelectedPoint = null;
                }

                this.RaisePropertyChanged(nameof(SelectedRouteVertex));
                this.RaisePropertyChanged(nameof(CopyRouteVertexText));
            })
            .DisposeWith(_lifetime);
    }

    private void SubscribeToTracking()
    {
        if (_tracking is not null)
        {
            _tracking.PropertyChanged += TrackingPropertyChanged;
        }
    }

    private void TrackingPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ITrackingViewModel.IsLocationEnabled)
            or nameof(ITrackingViewModel.CurrentLocation) or nameof(ITrackingViewModel.LocationState))
        {
            this.RaisePropertyChanged(nameof(CanCenterOnLocation));
        }

        if (e.PropertyName == nameof(ITrackingViewModel.CoverageStatus))
        {
            this.RaisePropertyChanged(nameof(LocationCoverageStatus));
            this.RaisePropertyChanged(nameof(HasLocationCoverageWarning));
            this.RaisePropertyChanged(nameof(HasMapFooter));
        }
    }

    private async Task<bool> AddAtAsync(GeoCoordinate coordinate)
    {
        long openedVersion = _openedVersion;
        try
        {
            EnsureInBounds(coordinate, "Для этой точки нет данных в офлайн-пакете.");
            await _session.AddAsync(coordinate, CancellationToken.None);
            if (openedVersion == _openedVersion)
            {
                RefreshAfterChange();
                return true;
            }
        }
        catch (PlanningException ex)
        {
            Status = ex.Message;
        }
        return false;
    }

    private async Task AddManuallyAsync()
    {
        string latitude = LatitudeText;
        string longitude = LongitudeText;
        if (!GeoCoordinateParser.TryParse(latitude, longitude, out GeoCoordinate coordinate, out string error))
        {
            Status = error;
            return;
        }

        if (await AddAtAsync(coordinate) && LatitudeText == latitude && LongitudeText == longitude)
        {
            LatitudeText = "";
            LongitudeText = "";
        }
    }

    private void DeleteSelectedPoint()
    {
        if (SelectedPoint is { } point)
        {
            Change(() => _session.Remove(point.Id));
        }
    }

    private void SelectPointById(Guid id)
    {
        SelectedPoint = Points.FirstOrDefault(point => point.Id == id);
        Status = SelectedPoint is { } point
            ? $"Выбрана точка {point.Number}: {point.Display}."
            : Status;
    }

    private async Task ReorderByIdAsync(WaypointReorder request)
    {
        int source = _pointRows.IndexOf(request.PointId);
        if (source >= 0 && source != request.TargetIndex
            && request.TargetIndex >= 0 && request.TargetIndex < Points.Count)
        {
            long openedVersion = _openedVersion;
            bool rebuild = SelectedRoute is not null || IsBusy;
            Task previousCalculation = _calculations.Completion;
            long revision = _session.Revision;
            Change(() => _session.Reorder(source, request.TargetIndex));
            if (_session.Revision == revision)
            {
                return;
            }
            if (rebuild)
            {
                // An in-flight calculation must finish cancelling before its replacement
                // starts; otherwise a second drop could leave the route empty.
                await previousCalculation;
                bool calculationInProgress = _calculations.IsBusy;
                IsBusy = calculationInProgress;
                // CanBuild is a UI notification and can still reflect the cancelled calculation.
                if (!_disposed && !calculationInProgress && _session.Points.Count >= 2
                    && openedVersion == _openedVersion)
                {
                    await BuildAsync();
                }
            }
        }
    }

    private void ChooseRouteById(Guid id)
    {
        SelectedRoute = Alternatives.FirstOrDefault(route => route.Id == id);
        if (SelectedRoute is { } route)
        {
            Status = route.IsConceptual ? RouteMetricsFormatter.ConceptualCrossingLabel : $"На карте: {route.Name}, {route.Metrics.LengthMetres:N0} м.";
        }
    }

    private async Task CopySelectedCoordinatesAsync()
    {
        if (SelectedPoint is not { } point)
        {
            return;
        }

        await CopyCoordinateAsync(point.Coordinate, point.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task CopyCoordinateAsync(GeoCoordinate coordinate, string number)
    {
        try
        {
            await _clipboard.SetTextAsync(coordinate.ToString());
            Status = $"Скопирована точка {number}: {coordinate}.";
        }
        catch (Exception ex)
        {
            Status = $"Не удалось скопировать координаты: {ex.Message}";
        }
    }

    private void UpdateRoutePresentation(RouteAlternative? route)
    {
        RouteChoices.Clear();
        List<RouteVertexRow> vertices = [];
        bool hasAlternatives = Alternatives.Count > 1;
        double reserve = _resultOptions.ReserveFraction;
        double? shortest = hasAlternatives
            ? Alternatives.Min(candidate => candidate.Metrics.CableLengthMetres(reserve)) : null;
        foreach (RouteAlternative alternative in Alternatives)
        {
            RouteChoices.Add(new RouteChoice(
                alternative.Id,
                RouteMetricsFormatter.ChoiceTitle(alternative, hasAlternatives),
                RouteMetricsFormatter.FormatChoiceLength(alternative, reserve, shortest),
                alternative.Id == route?.Id,
                RouteMetricsFormatter.ChoiceForest(alternative.Metrics),
                alternative.Metrics.FieldMetres >= 0.5 ? $"Поле {alternative.Metrics.FieldMetres:N0} м" : "",
                alternative.Metrics.PotentialBridgeCrossings > 0 ? $"Мосты {alternative.Metrics.PotentialBridgeCrossings}" : "",
                alternative.Metrics.PotentialGasPipelineCrossings > 0
                    ? $"Газопроводы: {alternative.Metrics.PotentialGasPipelineCrossings}" : "",
                RouteMetricsFormatter.ChoiceCrossings(alternative),
                alternative.ProjectComparison is { BuiltUpMetres: >= 0.5 } comparison ? $"Застройка {comparison.BuiltUpMetres:N0} м" : ""));
        }

        if (route is not null)
        {
            foreach (RouteVertexRow vertex in RouteVertexProjection.Project(route, Points.Select(point => point.Coordinate).ToArray()))
            {
                vertices.Add(vertex);
            }
        }

        _routeVertices.SetVertices(vertices);
        this.RaisePropertyChanged(nameof(HasAlternatives));

        MetricsText = route is null
            ? "Актуальный маршрут не выбран."
            : RouteMetricsFormatter.Format(route, _resultOptions);
    }

    private void EnsureInBounds(GeoCoordinate coordinate, string errorMessage)
    {
        if (!_mapLoader.Info.Contains(coordinate))
        {
            throw new PlanningException(errorMessage);
        }
    }

    public async Task LoadMapAreaAsync(GeoBounds bounds, CancellationToken ct, double metresPerPixel = 0)
    {
        MapAreaLoadResult? result = await _mapLoader.LoadLatestAsync(bounds, metresPerPixel, ct);
        if (_disposed || result is null || !_mapLoader.IsCurrent(result))
        {
            return;
        }

        switch (result)
        {
            case MapAreaFailed failed:
                MapStatus = $"Ошибка загрузки карты: {failed.Message}";
                break;

            case MapAreaLoaded loaded:
                Features = Array.AsReadOnly(loaded.Features.ToArray());
                MapVersion++;
                MapStatus = loaded.Features.Count > 0
                    ? ""
                    : "Для этой области нет данных в офлайн-пакете.";
                break;

            default:
                throw new InvalidOperationException("Неизвестный результат загрузки карты.");
        }
    }

    public async Task MovePointAsync(Guid id, GeoCoordinate coordinate)
    {
        if (_disposed)
        {
            return;
        }

        long openedVersion = _openedVersion;
        Guid? selected = SelectedPoint?.Id;
        PointMoveResult? result = await _calculations.MovePointAsync(id, coordinate);
        if (openedVersion != _openedVersion)
        {
            return;
        }
        if (result is { Success: true })
        {
            RefreshAfterChange(selected ?? id);
        }
        else if (result?.Error is { } error)
        {
            Status = error.Message;
        }
    }

    public void ReportUnexpectedError(Exception error)
    {
        if (_disposed)
        {
            return;
        }

        Console.Error.WriteLine(error);
        Status = "Операция не выполнена из-за внутренней ошибки. Повторите действие.";
    }

    private void Reorder(int direction)
    {
        if (SelectedPoint is not { } p)
        {
            return;
        }

        int oldIndex = _pointRows.IndexOf(p.Id);
        int newIndex = oldIndex + direction;
        if (newIndex >= 0 && newIndex < Points.Count)
        {
            Change(() => _session.Reorder(oldIndex, newIndex));
        }
    }

    private void Change(Action operation)
    {
        try
        {
            Guid? selected = SelectedPoint?.Id;
            operation();
            RefreshAfterChange(selected);
        }
        catch (PlanningException ex)
        {
            Status = ex.Message;
        }
    }

    private void RefreshAfterChange(Guid? selected = null)
    {
        _calculations.Invalidate();
        IsSavePromptOpen = false;
        SaveStatus = "";
        Alternatives.Clear();
        RouteChoices.Clear();
        SelectedRoute = null;
        SelectedPoint = _pointRows.Refresh(_session.Points, selected);
        PointCount = Points.Count;
        Status = "Точки изменены. Для актуальных результатов постройте маршруты.";
    }

    private async Task BuildAsync()
    {
        try
        {
            IsBusy = true;
            IsSavePromptOpen = false;
            SaveStatus = "";
            Waypoint[] points = _session.Points.ToArray();
            Alternatives.Clear();
            RouteChoices.Clear();
            SelectedRoute = null;
            Status = "Анализ местности и поиск маршрутов…";
            RouteCalculationResult? result = await _calculations.BuildAsync(_documentOptions);
            if (result is null || !_calculations.IsCurrent(result))
            {
                return;
            }

            if (result is { Outcome: RouteCalculationOutcome.Completed, Options: { } options })
            {
                _resultOptions = options;
                _resultPoints = points;
                _resultOrigin = new(typeof(MapViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
                    DataInfo.DatabaseIdentity);
                foreach (RouteAlternative route in result.Routes)
                {
                    Alternatives.Add(route);
                }

                SelectedRoute = Alternatives.FirstOrDefault();
                Status = result.Routes.Any(route => route.IsConceptual)
                    ? RouteMetricsFormatter.ConceptualCrossingLabel
                    : result.Routes.Count > 0
                    ? $"Найдено различных маршрутов: {result.Routes.Count}. Разрешённость строительства не подтверждена."
                    : "Допустимые маршруты не найдены.";
            }
            else
            {
                Status = result.Outcome == RouteCalculationOutcome.Cancelled
                    ? "Расчёт отменён. Актуальных маршрутов нет."
                    : $"Не удалось построить маршрут: {result.Error}";
            }
        }
        finally
        {
            IsBusy = _calculations.IsBusy;
        }
    }

    private void SaveCurrentRoute()
    {
        if (SelectedRoute is not { } selected || _savedRoutes is null)
        {
            return;
        }
        try
        {
            SavedRoute snapshot = new(Guid.NewGuid(), RouteName, DateTimeOffset.UtcNow,
                _resultPoints, Alternatives.ToArray(), selected.Id, _resultOptions);
            _savedRoutes.Add(snapshot);
            IsSavePromptOpen = false;
            SaveStatus = "Маршрут сохранён в «Сохранённых».";
        }
        catch (Exception ex) when (ex is PlanningException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            SaveStatus = "Не удалось сохранить маршрут: " + ex.Message;
        }
    }

    public bool ConsumeRouteOpen()
    {
        bool pending = _pendingRouteOpen;
        _pendingRouteOpen = false;
        return pending;
    }

    public bool OpenSavedRoute(Guid id)
    {
        if (_disposed || _savedRoutes is null)
        {
            return false;
        }
        // Read and validate everything before invalidating or replacing the working state.
        SavedRoute snapshot = _savedRoutes.Read(id);
        OpenDocumentEntry(RouteDocumentEntry.FromSnapshot(snapshot, null), useResult: true);
        return true;
    }

    public RouteDocumentEntry CaptureDocumentEntry()
    {
        IReadOnlyList<Waypoint> points = HasRoute ? _resultPoints : _session.Points.ToArray();
        RoutingOptions options = (HasRoute ? _resultOptions : _documentOptions ?? _settings?.Load() ?? new())
            with
        { PreferOverheadGasCrossings = true };
        RouteDocumentEntry entry = new(Guid.NewGuid(), RouteName, DateTimeOffset.UtcNow, points, options,
            Alternatives.ToArray(), SelectedRoute?.Id, Description: _documentDescription, Origin: HasRoute ? _resultOrigin : null);
        entry.Validate();
        return entry;
    }

    public void OpenDocumentEntry(RouteDocumentEntry entry, bool useResult)
    {
        entry.Validate();
        if (!useResult && entry.Points.Any(point => !DataInfo.Contains(point.Coordinate)))
        {
            throw new PlanningException("Точки маршрута находятся вне загруженного пакета. Откройте подходящую карту.", PlanningErrorReason.PointOutsidePackage);
        }
        SavedRoute snapshot = entry.ToSnapshot();
        if (useResult)
        {
            snapshot.Validate();
        }
        _calculations.Invalidate();
        _session.Restore(snapshot.Points);
        _openedVersion++;
        _resultOptions = snapshot.Options;
        _resultPoints = snapshot.Points;
        _documentOptions = snapshot.Options with { PreferOverheadGasCrossings = true };
        _documentDescription = entry.Description;
        _resultOrigin = entry.Origin;
        RouteName = snapshot.Name ?? "";
        SelectedPoint = _pointRows.Refresh(_session.Points, null);
        PointCount = Points.Count;
        Alternatives.Clear();
        foreach (RouteAlternative route in useResult ? snapshot.Alternatives : [])
        {
            Alternatives.Add(route);
        }
        SelectedRoute = Alternatives.FirstOrDefault(route => route.Id == snapshot.SelectedAlternativeId);
        IsSavePromptOpen = false;
        SaveStatus = "";
        ViewportState = null;
        _tracking?.DisableFollowing();
        _pendingRouteOpen = true;
        OpenedRouteVersion++;
        Status = SelectedRoute?.IsConceptual == true
            ? RouteMetricsFormatter.ConceptualCrossingLabel
            : useResult ? "Открыт сохранённый расчёт. Данные не пересчитывались."
            : $"Загружены точки и параметры: сетка {_documentOptions.CellSizeMetres:N0} м.";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _calculations.Dispose();
        _mapLoader.Invalidate();
        if (_tracking is not null)
        {
            _tracking.PropertyChanged -= TrackingPropertyChanged;
        }
        _lifetime.Dispose();
    }
}
