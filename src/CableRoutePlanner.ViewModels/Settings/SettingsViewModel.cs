using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using ReactiveUI;
using ReactiveUI.Fody.Helpers;

namespace CableRoutePlanner.ViewModels;

public sealed class SettingsViewModel : ReactiveObject, IRoutableViewModel, IDisposable
{
    private readonly ISettingsStore _store;
    private readonly ILocationController? _locationController;
    private readonly CompositeDisposable _lifetime = new();
    private RoutingOptions _saved = new();
    private bool _loadFailed;
    private bool _showLocation;
    private readonly IForestDisplaySettings? _forestDisplay;

    [Reactive] public bool ShowForestInformation { get; private set; } = true;
    public bool HasCanopySamples { get; }
    public ReactiveCommand<Unit, Unit> ToggleForestInformation { get; }

    public string UrlPathSegment => "Настройки";
    public IScreen HostScreen { get; }

    // NumericUpDown.Value is decimal?; keep the same type, including an empty input.
    [Reactive]
    public decimal? CellSize
    {
        get; set;
    }
    [Reactive]
    public decimal? ReservePercent
    {
        get; set;
    }
    [Reactive]
    public decimal? MaxRouteLengthMetres
    {
        get; set;
    }
    [Reactive] public string Status { get; private set; } = "";

    [Reactive] public bool ExploreForestDetours { get; set; }
    [Reactive] public bool ExploreBuiltUpDetours { get; set; }
    [Reactive] public bool ExploreCrossingDetours { get; set; }

    public static string ProjectDetourHint =>
        $"Дополнительный путь может быть длиннее прямой максимум на {ProjectDetourPolicy.MaximumLengthFactor - 1:P0}. "
        + $"Застройка — участки с {ProjectDetourPolicy.MinimumBuildings} и более зданиями в радиусе {ProjectDetourPolicy.BuildingRadiusMetres:N0} м.";

    public bool IsLocationSupported => _locationController?.IsSupported == true;

    public bool ShowLocation
    {
        get => _showLocation;
        private set => this.RaiseAndSetIfChanged(ref _showLocation, value);
    }

    public string LocationStatus => _locationController?.State.Message ?? "";

    public ReactiveCommand<Unit, Unit> ToggleLocation
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> OpenLocationSettings
    {
        get; private set;
    }

    public decimal MinimumRouteLengthMetres { get; } = (decimal)RoutingOptions.MinRouteLengthMetres;

    public decimal MaximumRouteLengthMetres { get; } = (decimal)RoutingOptions.MaxRouteLengthLimitMetres;

    public string RouteLengthRangeText =>
        $"Максимальная длина маршрута, м ({MinimumRouteLengthMetres:N0}–{MaximumRouteLengthMetres:N0})";

    public bool HasChanges => ExploreForestDetours != _saved.ExploreForestDetours
        || ExploreBuiltUpDetours != _saved.ExploreBuiltUpDetours
        || ExploreCrossingDetours != _saved.ExploreCrossingDetours
        || CellSize != (decimal)_saved.CellSizeMetres
        || ReservePercent != (decimal)(_saved.ReserveFraction * 100)
        || MaxRouteLengthMetres != (decimal)_saved.MaxRouteLengthMetres;

    public bool CanSave => HasChanges && CellSize is >= 5 and <= 200
        && ReservePercent is >= 0 and <= 100
        && MaxRouteLengthMetres >= MinimumRouteLengthMetres
        && MaxRouteLengthMetres <= MaximumRouteLengthMetres && !_loadFailed;

    public bool CanReset => _loadFailed;

    public ReactiveCommand<Unit, Unit> Save
    {
        get; private set;
    }

    public ReactiveCommand<Unit, Unit> ResetDefaults
    {
        get; private set;
    }

    public SettingsViewModel(IScreen screen, ISettingsStore store, ILocationController? locationController = null,
        IForestDisplaySettings? forestDisplay = null, IGeodataRepository? geodata = null)
    {
        HostScreen = screen;
        _store = store;
        _locationController = locationController;
        ShowLocation = locationController?.IsEnabled == true;
        _forestDisplay = forestDisplay;
        HasCanopySamples = geodata?.Info.HasCanopySamples == true;
        ToggleForestInformation = ReactiveCommand.Create(ToggleForest).DisposeWith(_lifetime);
        Reload();
        SetupSubscriptions();
        InitializeCommands();
        if (_locationController is not null)
        {
            _locationController.PropertyChanged += LocationControllerPropertyChanged;
        }
    }

    private void ToggleForest()
    {
        try
        {
            bool enabled = !ShowForestInformation;
            if (_forestDisplay is not null)
            {
                _forestDisplay.ShowForestInformation = enabled;
            }
            ShowForestInformation = enabled;
        }
        catch (Exception ex)
        {
            Status = $"Ошибка сохранения настройки карты: {ex.Message}";
        }
    }

    private void SetupSubscriptions() =>
        this.WhenAnyValue(x => x.CellSize, x => x.ReservePercent, x => x.MaxRouteLengthMetres,
                x => x.ExploreForestDetours, x => x.ExploreBuiltUpDetours, x => x.ExploreCrossingDetours)
            .Subscribe(_ => NotifyChanges()).DisposeWith(_lifetime);

    [MemberNotNull(nameof(Save), nameof(ResetDefaults), nameof(ToggleLocation), nameof(OpenLocationSettings))]
    private void InitializeCommands()
    {
        Save = ReactiveCommand.Create(SaveSettings, this.WhenAnyValue(x => x.CanSave))
            .DisposeWith(_lifetime);
        ResetDefaults = ReactiveCommand.Create(ResetSettings, this.WhenAnyValue(x => x.CanReset))
            .DisposeWith(_lifetime);
        ToggleLocation = ReactiveCommand.CreateFromTask(() => SetLocationEnabledAsync(!ShowLocation))
            .DisposeWith(_lifetime);
        OpenLocationSettings = ReactiveCommand.Create(() => _locationController?.OpenSystemSettings())
            .DisposeWith(_lifetime);
    }

    public async Task SetLocationEnabledAsync(bool enabled)
    {
        if (_locationController is null)
        {
            return;
        }

        try
        {
            await _locationController.SetEnabledAsync(enabled);
            ShowLocation = _locationController.IsEnabled;
            LocationStatusChanged();
        }
        catch (Exception ex)
        {
            Status = $"Ошибка включения геолокации: {ex.Message}";
        }
    }

    public bool HasLocationStatus => !string.IsNullOrWhiteSpace(LocationStatus);

    public void Reload()
    {
        try
        {
            _saved = _store.Load();
            CellSize = (decimal)_saved.CellSizeMetres;
            ReservePercent = (decimal)(_saved.ReserveFraction * 100);
            MaxRouteLengthMetres = (decimal)_saved.MaxRouteLengthMetres;
            _loadFailed = false;
            Status = "";
            NotifyChanges();
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            RoutingOptions defaults = new();
            _saved = defaults;
            CellSize = (decimal)defaults.CellSizeMetres;
            ReservePercent = (decimal)(defaults.ReserveFraction * 100);
            MaxRouteLengthMetres = (decimal)defaults.MaxRouteLengthMetres;
            Status = $"Ошибка загрузки настроек: {ex.Message}";
            NotifyChanges();
        }
        ExploreForestDetours = _saved.ExploreForestDetours;
        ExploreBuiltUpDetours = _saved.ExploreBuiltUpDetours;
        ExploreCrossingDetours = _saved.ExploreCrossingDetours;
        LoadForestDisplay();
    }

    private void LoadForestDisplay()
    {
        try
        {
            ShowForestInformation = _forestDisplay?.ShowForestInformation ?? true;
        }
        catch (Exception ex)
        {
            Status = $"Ошибка загрузки настройки карты: {ex.Message}";
        }
    }

    private void ResetSettings()
    {
        try
        {
            _store.Save(new RoutingOptions());
            Reload();
            Status = "Настройки сброшены к значениям по умолчанию.";
        }
        catch (Exception ex)
        {
            Status = $"Ошибка восстановления настроек: {ex.Message}";
        }
    }

    private void SaveSettings()
    {
        try
        {
            // Preserve settings which are not edited by this screen.
            RoutingOptions options = _store.Load() with
            {
                PreferOverheadGasCrossings = true,
                ExploreForestDetours = ExploreForestDetours,
                ExploreBuiltUpDetours = ExploreBuiltUpDetours,
                ExploreCrossingDetours = ExploreCrossingDetours,
                CellSizeMetres = (double)CellSize!.Value,
                ReserveFraction = (double)ReservePercent!.Value / 100,
                MaxRouteLengthMetres = (double)MaxRouteLengthMetres!.Value
            };
            _store.Save(options);
            _saved = _store.Load();
            NotifyChanges();
            Status = "Настройки сохранены. Применяются при следующем расчёте.";
        }
        catch (Exception ex)
        {
            Status = $"Ошибка сохранения: {ex.Message}";
        }
    }

    private void NotifyChanges()
    {
        this.RaisePropertyChanged(nameof(HasChanges));
        this.RaisePropertyChanged(nameof(CanSave));
        this.RaisePropertyChanged(nameof(CanReset));
    }

    private void LocationControllerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ILocationController.IsEnabled)
            or nameof(ILocationController.State))
        {
            ShowLocation = _locationController?.IsEnabled == true;
            LocationStatusChanged();
        }
    }

    private void LocationStatusChanged()
    {
        this.RaisePropertyChanged(nameof(IsLocationSupported));
        this.RaisePropertyChanged(nameof(LocationStatus));
        this.RaisePropertyChanged(nameof(HasLocationStatus));
    }

    public void Dispose()
    {
        if (_locationController is not null)
        {
            _locationController.PropertyChanged -= LocationControllerPropertyChanged;
        }

        _lifetime.Dispose();
    }
}
