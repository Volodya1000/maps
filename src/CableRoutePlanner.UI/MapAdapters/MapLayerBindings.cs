using System.Collections.Specialized;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using ReactiveUI;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class MapLayerBindings
{
    public static void Bind(MapViewModel viewModel, IMapAdapter adapter, CompositeDisposable lifetime)
    {
        CollectionChanges(viewModel.Points)
            .Subscribe(_ => adapter.SetPoints(viewModel.Points.ToArray())).DisposeWith(lifetime);
        CollectionChanges(viewModel.Alternatives)
            .Subscribe(_ => adapter.SetRoutes(viewModel.Alternatives.ToArray(), viewModel.SelectedRoute?.Id)).DisposeWith(lifetime);
        CollectionChanges(viewModel.RouteVertices)
            .Subscribe(_ => adapter.SetRouteVertices(viewModel.RouteVertices.ToArray(), viewModel.ShowAllRouteVertices)).DisposeWith(lifetime);
        viewModel.WhenAnyValue(vm => vm.SelectedRoute)
            .Subscribe(_ => adapter.SetRoutes(viewModel.Alternatives.ToArray(), viewModel.SelectedRoute?.Id)).DisposeWith(lifetime);
        viewModel.WhenAnyValue(vm => vm.SelectedRoute, vm => vm.ShowRoadContacts)
            .Subscribe(state => adapter.SetRoadContacts(state.Item2 ? state.Item1?.RoadContacts ?? [] : []))
            .DisposeWith(lifetime);
        viewModel.WhenAnyValue(vm => vm.SelectedRouteVertex, vm => vm.ShowAllRouteVertices)
            .Subscribe(_ => adapter.SetRouteVertices(viewModel.RouteVertices.ToArray(), viewModel.ShowAllRouteVertices)).DisposeWith(lifetime);
        viewModel.WhenAnyValue(vm => vm.Elevation)
            .Select(state => state?.CursorSample?.Coordinate)
            .DistinctUntilChanged()
            .Subscribe(adapter.SetElevationCursor)
            .DisposeWith(lifetime);
        viewModel.WhenAnyValue(vm => vm.ShowSatellite)
            .Subscribe(adapter.SetSatelliteVisible).DisposeWith(lifetime);
        PlaceSearchBindings.Bind(viewModel.Search, adapter, lifetime);
        viewModel.WhenAnyValue(vm => vm.AddMode, vm => vm.Search.IsOpen)
            .Subscribe(state => adapter.SetAddMode(state.Item1 && !state.Item2)).DisposeWith(lifetime);
        if (viewModel.Tracking is { } tracking)
        {
            tracking.WhenAnyValue(vm => vm.CurrentLocation, vm => vm.CurrentHeading)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ =>
                {
                    bool? insideCoverage = tracking.CurrentLocation is { } location
                        ? viewModel.DataInfo.Contains(location.Coordinate)
                        : null;
                    tracking.SetCoverage(insideCoverage);
                    adapter.SetLocation(tracking.CurrentLocation, tracking.CurrentHeading, insideCoverage == true);
                })
                .DisposeWith(lifetime);
            tracking.WhenAnyValue(vm => vm.Progress)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(adapter.SetProgress)
                .DisposeWith(lifetime);
            adapter.ManualCameraUsed += tracking.DisableFollowing;
            Disposable.Create(() => adapter.ManualCameraUsed -= tracking.DisableFollowing).DisposeWith(lifetime);
        }
        viewModel.WhenAnyValue(vm => vm.MapVersion)
            .Select(_ => Observable.FromAsync(() => adapter.SetFeaturesAsync(viewModel.Features))
                .ObserveOn(RxApp.MainThreadScheduler)
                .Catch<Unit, Exception>(error => Report(viewModel, error)))
            .Switch().Subscribe().DisposeWith(lifetime);
        adapter.ViewportChangedStream
            .Throttle(TimeSpan.FromMilliseconds(200), RxApp.MainThreadScheduler)
            .Select(viewport => Observable.FromAsync(token =>
                    viewModel.LoadMapAreaAsync(viewport.Bounds, token, viewport.Resolution))
                .Catch<Unit, OperationCanceledException>(_ => Observable.Empty<Unit>())
                .ObserveOn(RxApp.MainThreadScheduler)
                .Catch<Unit, Exception>(error => Report(viewModel, error)))
            .Switch().Subscribe().DisposeWith(lifetime);
    }

    private static IObservable<System.Reactive.EventPattern<NotifyCollectionChangedEventArgs>> CollectionChanges(INotifyCollectionChanged collection) =>
        Observable.FromEventPattern<NotifyCollectionChangedEventHandler, NotifyCollectionChangedEventArgs>(
            handler => collection.CollectionChanged += handler, handler => collection.CollectionChanged -= handler);

    private static IObservable<Unit> Report(MapViewModel viewModel, Exception error)
    {
        viewModel.ReportUnexpectedError(error);
        return Observable.Empty<Unit>();
    }
}
