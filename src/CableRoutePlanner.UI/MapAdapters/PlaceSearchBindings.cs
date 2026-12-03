using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.ViewModels;
using NetTopologySuite.IO;
using ReactiveUI;

namespace CableRoutePlanner.UI.MapAdapters;

internal static class PlaceSearchBindings
{
    public static void Bind(PlaceSearchViewModel search, IMapAdapter adapter, CompositeDisposable lifetime)
    {
        adapter.SearchFocusFailedStream.Subscribe(search.ReportFocusUnavailable).DisposeWith(lifetime);
        search.WhenAnyValue(vm => vm.SelectedResult)
            .Subscribe(result =>
            {
                try
                {
                    adapter.SetSearchResult(result);
                }
                catch (Exception error) when (result is not null && error is ParseException or ArgumentException or EndOfStreamException)
                {
                    search.ReportInvalidGeometry(result);
                }
            }).DisposeWith(lifetime);
    }
}
