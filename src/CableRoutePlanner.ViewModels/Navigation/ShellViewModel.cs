using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed class ShellViewModel : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _lifetime = new();
    private readonly SettingsViewModel _settings;
    private readonly MapViewModel _map;
    private readonly SavedRoutesViewModel? _saved;
    private Func<IObservable<IRoutableViewModel>>? _pendingNavigation;
    private bool _allowCloseWithUnsavedChanges;

    [Reactive]
    public bool ShowUnsavedWarning
    {
        get; private set;
    }
    public ReactiveCommand<Unit, Unit> StayOnSettings
    {
        get; private set;
    }
    public ReactiveCommand<Unit, IRoutableViewModel> DiscardAndLeave
    {
        get; private set;
    }

    [Reactive] public bool IsSaved { get; private set; }
    public ReactiveCommand<Unit, IRoutableViewModel> ShowSaved { get; private set; }

    public RoutingState Router { get; }

    [Reactive]
    public bool IsMap
    {
        get; private set;
    }

    [Reactive]
    public bool IsSettings
    {
        get; private set;
    }

    public ReactiveCommand<Unit, IRoutableViewModel> ShowMap
    {
        get; private set;
    }

    public ReactiveCommand<Unit, IRoutableViewModel> ShowSettings
    {
        get; private set;
    }

    public ReactiveCommand<Unit, IRoutableViewModel> Back
    {
        get; private set;
    }

    public ShellViewModel(IScreen screen, MapViewModel map, SettingsViewModel settings, SavedRoutesViewModel? saved = null)
    {
        Router = screen.Router;
        _settings = settings;
        _map = map;
        _saved = saved;
        InitializeCommands();
        SetupSubscriptions();
        Router.NavigateAndReset.Execute(_map).Subscribe().DisposeWith(_lifetime);
    }

    [MemberNotNull(nameof(StayOnSettings), nameof(DiscardAndLeave), nameof(Back), nameof(ShowMap), nameof(ShowSettings), nameof(ShowSaved))]
    private void InitializeCommands()
    {
        StayOnSettings = ReactiveCommand.Create(Stay).DisposeWith(_lifetime);
        DiscardAndLeave = ReactiveCommand.CreateFromObservable(Discard).DisposeWith(_lifetime);
        Back = ReactiveCommand.CreateFromObservable(() => Guard(NavigateBack), Router.NavigateBack.CanExecute).DisposeWith(_lifetime);
        ShowMap = Command(_map);
        ShowSettings = Command(_settings);
        ShowSaved = Command(_saved is { } saved ? saved : _map);
        _saved?.Open.Where(opened => opened)
            .SelectMany(_ => NavigateTo(_map)).Subscribe().DisposeWith(_lifetime);
        _map.Files.Open.Merge(_map.Files.Rebuild).Where(opened => opened)
            .SelectMany(_ => NavigateTo(_map)).Subscribe().DisposeWith(_lifetime);
    }

    private void SetupSubscriptions() => Router.CurrentViewModel.Subscribe(CurrentScreenChanged).DisposeWith(_lifetime);

    private void CurrentScreenChanged(IRoutableViewModel? vm)
    {
        IsSaved = vm is SavedRoutesViewModel;
        IsMap = vm is MapViewModel;
        IsSettings = vm is SettingsViewModel;
    }

    private void Stay()
    {
        _pendingNavigation = null;
        ShowUnsavedWarning = false;
    }

    private IObservable<IRoutableViewModel> Discard()
    {
        Func<IObservable<IRoutableViewModel>>? navigate = _pendingNavigation;
        if (Router.GetCurrentViewModel() is SettingsViewModel && _settings.HasChanges)
        {
            _settings.Reload();
        }
        Stay();
        return navigate?.Invoke() ?? Observable.Return(Router.GetCurrentViewModel()!);
    }

    private IObservable<IRoutableViewModel> NavigateBack()
    {
        if (Router.GetCurrentViewModel() is SettingsViewModel)
        {
            _settings.Reload();
        }
        return Router.NavigateBack.Execute();
    }

    private ReactiveCommand<Unit, IRoutableViewModel> Command(IRoutableViewModel vm) =>
        ReactiveCommand.CreateFromObservable(() => NavigateTo(vm)).DisposeWith(_lifetime);

    private IObservable<IRoutableViewModel> NavigateTo(IRoutableViewModel vm)
    {
        if (ReferenceEquals(Router.GetCurrentViewModel(), vm))
        {
            return Observable.Return(vm);
        }

        return Guard(() =>
        {
            if (vm is SettingsViewModel)
            {
                _settings.Reload();
                Router.NavigationStack.Clear();
                Router.NavigationStack.Add(_map);
                return Router.Navigate.Execute(_settings);
            }

            if (vm is SavedRoutesViewModel saved)
            {
                saved.Reload();
            }
            if (vm is MapViewModel)
            {
                return Router.NavigateAndReset.Execute(_map);
            }
            Router.NavigationStack.Clear();
            Router.NavigationStack.Add(_map);
            return Router.Navigate.Execute(vm);
        });
    }

    public bool TryClosePlaceSearch()
    {
        if (!IsMap || !_map.Search.IsOpen)
        {
            return false;
        }
        _map.Search.Close.Execute().Subscribe();
        return true;
    }

    public bool RequestClose(Action close)
    {
        if (_allowCloseWithUnsavedChanges)
        {
            _allowCloseWithUnsavedChanges = false;
            return true;
        }

        if (Router.GetCurrentViewModel() is not SettingsViewModel || !_settings.HasChanges)
        {
            return true;
        }

        _pendingNavigation = () =>
        {
            _allowCloseWithUnsavedChanges = true;
            try
            {
                close();
            }
            finally
            {
                _allowCloseWithUnsavedChanges = false;
            }

            return Observable.Return(Router.GetCurrentViewModel()!);
        };
        ShowUnsavedWarning = true;
        return false;
    }

    private IObservable<IRoutableViewModel> Guard(Func<IObservable<IRoutableViewModel>> navigate)
    {
        if (Router.GetCurrentViewModel() is SettingsViewModel && _settings.HasChanges)
        {
            _pendingNavigation = navigate;
            ShowUnsavedWarning = true;
            return Observable.Return<IRoutableViewModel>(_settings);
        }
        _pendingNavigation = null;
        ShowUnsavedWarning = false;
        return navigate();
    }

    public void Dispose() => _lifetime.Dispose();
}
