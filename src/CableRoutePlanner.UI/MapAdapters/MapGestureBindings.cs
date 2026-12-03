using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using ReactiveUI;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class MapGestureBindings
{
    public static void Bind(MapViewModel viewModel, IMapAdapter adapter, CompositeDisposable lifetime)
    {
        adapter.PointAddedStream
            .Where(_ => !viewModel.IsForestInspectionEnabled)
            .SelectMany(point => viewModel.AddPoint.Execute(point))
            .Subscribe(_ => { }, viewModel.ReportUnexpectedError).DisposeWith(lifetime);

        viewModel.WhenAnyValue(vm => vm.IsForestInspectionEnabled)
            .Subscribe(_ => viewModel.ShowForestInformation(null)).DisposeWith(lifetime);
        adapter.PointAddedStream
            .Where(_ => viewModel.IsForestInspectionEnabled)
            .Do(_ => viewModel.ShowForestInformation(null))
            .Select(point => Observable.FromAsync(token => adapter.FindForestAsync(point, token))
                .ObserveOn(RxApp.MainThreadScheduler)
                .TakeUntil(viewModel.WhenAnyValue(vm => vm.IsForestInspectionEnabled).Where(enabled => !enabled))
                .Catch<MapFeature?, OperationCanceledException>(_ => Observable.Empty<MapFeature?>())
                .Catch<MapFeature?, Exception>(error =>
                {
                    viewModel.ReportUnexpectedError(error);
                    return Observable.Return<MapFeature?>(null);
                })
                .Select(feature => (Coordinate: point, Feature: feature)))
            .Switch()
            .Subscribe(hit => viewModel.ShowForestInformation(
                viewModel.DataInfo.Contains(hit.Coordinate) ? hit.Feature : null)).DisposeWith(lifetime);

        adapter.WaypointSelectedStream
            .SelectMany(id => viewModel.SelectPoint.Execute(id))
            .Subscribe(_ => { }, viewModel.ReportUnexpectedError).DisposeWith(lifetime);

        adapter.RouteVertexSelectedStream
            .Subscribe(number => viewModel.SelectedRouteVertex =
                viewModel.RouteVertices.FirstOrDefault(vertex => vertex.Number == number))
            .DisposeWith(lifetime);

        adapter.PointMovedStream
            .Select(move => Observable.FromAsync(() => viewModel.MovePointAsync(move.Id, move.Coordinate))
                .ObserveOn(RxApp.MainThreadScheduler)
                .Do(_ => adapter.SetPoints(viewModel.Points.ToArray()))
                .Catch<Unit, Exception>(error =>
                {
                    viewModel.ReportUnexpectedError(error);
                    return Observable.Empty<Unit>();
                }))
            .Switch().Subscribe().DisposeWith(lifetime);
    }
}
