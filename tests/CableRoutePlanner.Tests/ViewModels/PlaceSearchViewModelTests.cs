using System.Reactive;
using ReactiveUI;
using System.Reactive.Threading.Tasks;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class PlaceSearchViewModelTests : ReactiveTestScope
{
    [Fact]
    public async Task TypingPublishesDuplicateContextAndSelectionClosesSearch()
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await backend.Started.Task;
        backend.Reply(0, Result("way/1", "Первый город"), Result("way/2", "Вторая деревня"));
        await search.Completion;

        Assert.Equal(2, search.Results.Count);
        Assert.NotEqual(search.Results[0].Result.Context, search.Results[1].Result.Context);
        await search.Choose.Execute(search.Results[1]).ToTask();
        Assert.Equal("way/2", search.SelectedResult!.SourceId);
        Assert.False(search.IsOpen);
    }

    [Fact]
    public async Task RapidTypingDiscardsLateReplyEvenWhenProviderIgnoresCancellation()
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "старая";
        await backend.Started.Task;
        Task old = search.Completion;
        backend.Started = new();
        search.Query = "новая";
        await backend.Started.Task;
        backend.Reply(1, Result("way/2", "Новая"));
        await search.Completion;
        backend.Reply(0, Result("way/1", "Старая"));
        await old;

        Assert.Equal("way/2", Assert.Single(search.Results).Result.SourceId);
        Assert.True(backend.Tokens[0].IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingOrDisposingPreventsLateResultAndSelection(bool dispose)
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await backend.Started.Task;
        Task pending = search.Completion;
        if (dispose)
        {
            search.Dispose();
        }
        else
        {
            await search.Close.Execute().ToTask();
        }
        backend.Reply(0, Result("way/1", "Город"));
        await pending;

        Assert.Empty(search.Results);
        Assert.Null(search.SelectedResult);
        Assert.True(backend.Tokens[0].IsCancellationRequested);
    }

    [Fact]
    public async Task LateFailureAfterClosingDoesNotEscapeOrReplaceStatus()
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await backend.Started.Task;
        Task pending = search.Completion;
        await search.Close.Execute().ToTask();
        backend.Requests[0].SetException(new IOException("late synthetic failure"));
        await pending;
        Assert.Empty(search.Results);
        Assert.False(search.IsBusy);
    }

    [Fact]
    public async Task PlatformBackClosesSearchBeforeNavigatingAwayFromMap()
    {
        using PlaceSearchViewModel search = new();
        NavigationHost host = new();
        PlanningSession session = new(TestData.Planner(), TestData.AllowAllValidator);
        MemoryData data = new();
        using MapViewModel map = new(host, session, new MapAreaLoader(data),
            new RouteCalculationService(session, new MemorySettings(), () => data.Info.Bounds), new MemoryClipboard(),
            placeSearch: search);
        using SettingsViewModel settings = new(host, new MemorySettings());
        using ShellViewModel shell = new(host, map, settings);
        await search.Open.Execute().ToTask();
        Assert.True(shell.TryClosePlaceSearch());
        Assert.False(search.IsOpen);
        Assert.True(shell.IsMap);
        Assert.False(shell.TryClosePlaceSearch());
    }

    [Fact]
    public async Task ExistingFixUpdatesDistanceAndRevocationHidesItWithoutRequestingPermission()
    {
        DeferredSearch backend = new();
        TrackingFixture tracking = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using PlaceSearchViewModel search = new(backend, tracking, () => now);
        await search.Open.Execute().ToTask();
        search.Query = "Садовая";
        await backend.Started.Task;
        backend.Reply(0, Result("way/1", "Город"));
        await search.Completion;
        Assert.Empty(Assert.Single(search.Results).DistanceText);
        tracking.Fix = new(TestData.P(0, 0), 10, now);
        tracking.Notify();
        Assert.Contains("по прямой", Assert.Single(search.Results).DistanceText);
        tracking.State = tracking.State with { Permission = LocationPermissionState.Denied };
        tracking.Notify();
        Assert.Empty(Assert.Single(search.Results).DistanceText);
        tracking.State = LocationServiceState.Enabled with { FixState = LocationFixState.Fresh };
        now = now.AddMinutes(1);
        tracking.Notify();
        Assert.Empty(Assert.Single(search.Results).DistanceText);
        Assert.Equal(0, tracking.EnableCalls);
    }

    [Fact]
    public async Task EmptyQueryClearsListWithoutEnumeratingThePackage()
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "   ";
        await search.Completion;
        Assert.Empty(backend.Tokens);
        Assert.Empty(search.Results);
        Assert.False(search.IsBusy);
    }

    [Theory]
    [InlineData(PlaceSearchAvailability.MissingIndex, "нет индекса")]
    [InlineData(PlaceSearchAvailability.UnsupportedIndex, "не поддерживается")]
    public async Task LegacyAndFuturePackagesExplainSearchAvailability(PlaceSearchAvailability availability, string text)
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "Город";
        await backend.Started.Task;
        backend.Requests[0].SetResult(new(availability, []));
        await search.Completion;
        Assert.Contains(text, search.Status);
        Assert.False(search.IsBusy);
    }

    [Fact]
    public async Task BackendFailureHasVisibleStatusAndDoesNotLeaveBusyState()
    {
        DeferredSearch backend = new();
        using PlaceSearchViewModel search = new(backend);
        await search.Open.Execute().ToTask();
        search.Query = "Город";
        await backend.Started.Task;
        backend.Requests[0].SetException(new IOException("synthetic fixture failure"));
        await search.Completion;
        Assert.Contains("недоступен", search.Status);
        Assert.False(search.IsBusy);
        Assert.Empty(search.Results);
    }

    internal static PlaceSearchResult Result(string source, string context) => new(source,
        PlaceKind.Street, "Садовая улица", context, "", TestData.Line(1, TerrainKind.Road, (0, 0), (100, 0)).Wkb,
        new(27, 54, 27.002, 54.001), TestData.P(50, 0), "Точка на улице");

    private sealed class TrackingFixture : ReactiveObject, ITrackingViewModel
    {
        public LocationServiceState State { get; set; } = LocationServiceState.Enabled with { FixState = LocationFixState.Fresh };
        public LocationMeasurement? Fix { get; set; }
        public int EnableCalls { get; private set; }
        public bool IsLocationSupported => true;
        public bool IsLocationEnabled => State.IsEnabled;
        public LocationServiceState LocationState => State;
        public LocationMeasurement? CurrentLocation => Fix;
        public HeadingMeasurement? CurrentHeading => null;
        public RouteProgressState? Progress => null;
        public string CoverageStatus => "";
        public bool HasRoute => false;
        public string CompactProgressText => "";
        public void Notify()
        {
            this.RaisePropertyChanged(nameof(CurrentLocation));
            this.RaisePropertyChanged(nameof(LocationState));
        }
        public Task SetLocationEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            EnableCalls++;
            return Task.CompletedTask;
        }
        public void SetRoute(RouteAlternative? route) { }
        public void SetCoverage(bool? isInsideCoverage) { }
        public void DisableFollowing() { }
        public void OpenSystemLocationSettings() { }
    }

    private sealed class DeferredSearch : IPlaceSearch
    {
        public TaskCompletionSource Started { get; set; } = new();
        public List<TaskCompletionSource<PlaceSearchResponse>> Requests { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];

        public Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken)
        {
            TaskCompletionSource<PlaceSearchResponse> response = new();
            Requests.Add(response);
            Tokens.Add(cancellationToken);
            Started.SetResult();
            return response.Task;
        }

        public void Reply(int request, params PlaceSearchResult[] results) =>
            Requests[request].SetResult(new(PlaceSearchAvailability.Available, results));
    }
}
