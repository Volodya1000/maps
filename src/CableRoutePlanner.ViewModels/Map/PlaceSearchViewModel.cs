using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.Application;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed record PlaceSearchRow(PlaceSearchResult Result, string DistanceText)
{
    public string Title => Result.Kind == PlaceKind.House ? $"{Result.Name}, {Result.HouseNumber}" : Result.Name;
    public string Context => Result.Context;
    public string KindText => Result.Kind switch
    {
        PlaceKind.Settlement => "Населённый пункт",
        PlaceKind.Street => "Улица",
        _ => "Дом"
    };
}

public sealed class PlaceSearchViewModel : ReactiveObject, IDisposable
{
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(180);
    private readonly IPlaceSearch? _search;
    private readonly ITrackingViewModel? _tracking;
    private readonly Func<DateTimeOffset> _clock;
    private readonly CompositeDisposable _lifetime = new();
    private CancellationTokenSource? _pending;
    private long _version;
    private bool _disposed;
    private string _query = "";

    public PlaceSearchViewModel(IPlaceSearch? search = null, ITrackingViewModel? tracking = null,
        Func<DateTimeOffset>? clock = null)
    {
        _search = search;
        _tracking = tracking;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Open = ReactiveCommand.Create(OpenSearch).DisposeWith(_lifetime);
        Close = ReactiveCommand.Create(CloseSearch).DisposeWith(_lifetime);
        Choose = ReactiveCommand.Create<PlaceSearchRow>(ChoosePlace).DisposeWith(_lifetime);
        ClearSelection = ReactiveCommand.Create(() => { SelectedResult = null; }).DisposeWith(_lifetime);
        this.WhenAnyValue(vm => vm.SelectedResult)
            .Subscribe(_ => this.RaisePropertyChanged(nameof(HasSelection))).DisposeWith(_lifetime);
        if (tracking is not null)
        {
            tracking.WhenAnyValue(vm => vm.CurrentLocation, vm => vm.LocationState, vm => vm.IsLocationEnabled)
                .ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => UpdateDistances()).DisposeWith(_lifetime);
            Observable.Interval(TimeSpan.FromSeconds(1)).ObserveOn(RxApp.MainThreadScheduler)
                .Subscribe(_ => UpdateDistances()).DisposeWith(_lifetime);
        }
    }

    public bool HasSelection => SelectedResult is not null;

    public ObservableCollection<PlaceSearchRow> Results { get; } = [];
    public Task Completion { get; private set; } = Task.CompletedTask;
    public ReactiveCommand<Unit, Unit> Open { get; }
    public ReactiveCommand<Unit, Unit> Close { get; }
    public ReactiveCommand<Unit, Unit> ClearSelection { get; }
    public ReactiveCommand<PlaceSearchRow, Unit> Choose { get; }
    [Reactive] public bool IsOpen { get; private set; }
    [Reactive] public bool IsBusy { get; private set; }
    [Reactive] public string Status { get; private set; } = "Введите населённый пункт, улицу или дом";
    [Reactive] public PlaceSearchResult? SelectedResult { get; private set; }

    public string Query
    {
        get => _query;
        set
        {
            if (string.Equals(_query, value, StringComparison.Ordinal))
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref _query, value);
            if (IsOpen && !_disposed)
            {
                Completion = QueryAsync(value);
            }
        }
    }

    private void OpenSearch()
    {
        if (!_disposed)
        {
            IsOpen = true;
            Completion = QueryAsync(Query);
        }
    }

    private void CancelPending()
    {
        _version++;
        _pending?.Cancel();
        _pending = null;
        IsBusy = false;
    }

    private void CloseSearch()
    {
        IsOpen = false;
        CancelPending();
        Results.Clear();
    }

    private async Task QueryAsync(string query)
    {
        CancelPending();
        Results.Clear();
        if (string.IsNullOrWhiteSpace(query))
        {
            Status = "Введите населённый пункт, улицу или дом";
            return;
        }
        if (query.Length > PlaceSearchLimits.QueryLength)
        {
            Status = $"Не более {PlaceSearchLimits.QueryLength} символов";
            return;
        }
        if (_search is null)
        {
            Status = "В этом пакете нет индекса поиска";
            return;
        }

        using CancellationTokenSource source = new();
        _pending = source;
        long version = _version;
        IsBusy = true;
        Status = "Поиск в офлайн-карте…";
        try
        {
            await Task.Delay(TypingDelay, source.Token);
            PlaceSearchResponse response = await _search.SearchAsync(query, source.Token);
            if (source.IsCancellationRequested || version != _version || !IsOpen || _disposed)
            {
                return;
            }
            foreach (PlaceSearchResult result in response.Results.Take(PlaceSearchLimits.ResultCount))
            {
                Results.Add(new(result, Distance(result)));
            }
            Status = response.Availability switch
            {
                PlaceSearchAvailability.MissingIndex => "В этом пакете нет индекса поиска",
                PlaceSearchAvailability.UnsupportedIndex => "Версия индекса поиска не поддерживается",
                _ => Results.Count == 0 ? "Ничего не найдено. Уточните название или адрес" : "Выберите место на карте"
            };
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // Replacement/close owns the visible state; this request has nothing to publish.
        }
        catch (Exception)
        {
            if (version == _version && !_disposed && IsOpen)
            {
                Results.Clear();
                Status = "Поиск недоступен. Проверьте офлайн-пакет";
            }
        }
        finally
        {
            if (ReferenceEquals(_pending, source))
            {
                _pending = null;
                IsBusy = false;
            }
        }
    }

    private void ChoosePlace(PlaceSearchRow row)
    {
        if (!IsOpen || !Results.Contains(row))
        {
            return;
        }
        _tracking?.DisableFollowing();
        CloseSearch();
        SelectedResult = row.Result;
    }

    public void ReportInvalidGeometry(PlaceSearchResult result)
    {
        if (!ReferenceEquals(SelectedResult, result))
        {
            return;
        }
        SelectedResult = null;
        IsOpen = true;
        Status = "Не удалось показать геометрию места. Проверьте офлайн-пакет";
    }

    public void ReportFocusUnavailable(PlaceSearchResult result)
    {
        if (!ReferenceEquals(SelectedResult, result))
        {
            return;
        }
        SelectedResult = null;
        IsOpen = true;
        Status = "Не удалось целиком показать место в пределах офлайн-карты";
    }

    private string Distance(PlaceSearchResult result) => _tracking is { IsLocationEnabled: true } tracking
        ? PlaceSearchDistance.Format(tracking.IsLocationSupported, tracking.LocationState, tracking.CurrentLocation, result, _clock())
        : "";

    private void UpdateDistances()
    {
        for (int index = 0; index < Results.Count; index++)
        {
            PlaceSearchRow row = Results[index];
            string distance = Distance(row.Result);
            if (!string.Equals(distance, row.DistanceText, StringComparison.Ordinal))
            {
                Results[index] = row with { DistanceText = distance };
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CloseSearch();
        _lifetime.Dispose();
    }
}
