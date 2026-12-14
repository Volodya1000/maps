using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Input;
using Avalonia.ReactiveUI;
using CableRoutePlanner.ViewModels;
using ReactiveUI;

namespace CableRoutePlanner.UI.Views;

public partial class PlaceSearchView : ReactiveUserControl<PlaceSearchViewModel>
{
    public void SetCompact(bool compact)
    {
        SearchLabel.IsVisible = !compact;
        OpenPlaceSearch.Classes.Set("compact-search", compact);
    }

    public PlaceSearchView()
    {
        InitializeComponent();
        this.WhenActivated(lifetime =>
        {
            ViewModel?.WhenAnyValue(vm => vm.IsOpen)
                .Subscribe(open =>
                {
                    if (open)
                    {
                        PlaceQuery.Focus();
                        PlaceQuery.SelectAll();
                    }
                    else if (PlaceQuery.IsKeyboardFocusWithin)
                    {
                        OpenPlaceSearch.Focus();
                    }
                }).DisposeWith(lifetime);
            Disposable.Create(() => ViewModel?.Close.Execute().Subscribe()).DisposeWith(lifetime);
        });
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && ViewModel is { IsOpen: true } search)
        {
            e.Handled = true;
            await search.Close.Execute().ToTask();
        }
    }
}
