using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.ViewModels;
using Mapsui;
using Mapsui.Projections;
using ReactiveUI;

namespace CableRoutePlanner.UI.MapAdapters;

public sealed class MapInformationPresenter : ReactiveObject
{
    private const double ScaleBarMaximumWidth = 80;
    // Avalonia uses device-independent pixels; physical display calibration is unknown.
    private const double NominalMetresPerDip = 0.0254 / 96;
    private static readonly NumberFormatInfo Numbers = new() { NumberGroupSeparator = " ", NumberDecimalSeparator = "." };
    private string _coordinates = "—";
    private string _elevation = "↑ —";
    private string _elevationDescription = "Высота поверхности в центре карты: нет данных DEM";
    private string _scale = "≈ 1:—";
    private string _zoom = "—/—";
    private string _distance = "—";
    private double _barWidth;

    private ForestReading? _forest;
    public string? Canopy => _forest?.Cover;
    public string? CanopyHeight => _forest?.Height;

    public string Coordinates { get => _coordinates; private set => this.RaiseAndSetIfChanged(ref _coordinates, value); }
    public string Elevation { get => _elevation; private set => this.RaiseAndSetIfChanged(ref _elevation, value); }
    public string ElevationDescription { get => _elevationDescription; private set => this.RaiseAndSetIfChanged(ref _elevationDescription, value); }
    public string Scale { get => _scale; private set => this.RaiseAndSetIfChanged(ref _scale, value); }
    public string Zoom { get => _zoom; private set => this.RaiseAndSetIfChanged(ref _zoom, value); }
    public string Distance { get => _distance; private set => this.RaiseAndSetIfChanged(ref _distance, value); }
    public double BarWidth { get => _barWidth; private set => this.RaiseAndSetIfChanged(ref _barWidth, value); }

    public IDisposable Bind(IObservable<MapViewportState> states, Navigator navigator, IElevationProvider? elevations, IGeodataRepository? geodata = null)
    {
        CompositeDisposable lifetime = new();
        states.Subscribe(state => Update(state, navigator)).DisposeWith(lifetime);
        states.Select(Center).DistinctUntilChanged()
            .Do(_ => SetElevation(new("↑ —", "Высота поверхности в центре карты: нет данных DEM")))
            .Select(center => Observable.FromAsync(token => Task.Run(() => ReadElevationAsync(elevations, center, token), token))
                .DelaySubscription(TimeSpan.FromMilliseconds(250))
                .ObserveOn(RxApp.MainThreadScheduler))
            .Switch()
            .Subscribe(SetElevation)
            .DisposeWith(lifetime);
        SetForest(null);
        if (geodata?.Info.HasCanopySamples == true)
        {
            states.Select(state => (Center: Center(state), state.Resolution)).DistinctUntilChanged()
                .Do(_ => SetForest(null))
                .Select(view => Observable.FromAsync(token => ForestMapInspector.ReadAsync(geodata, view.Center, view.Resolution, token))
                    .DelaySubscription(TimeSpan.FromMilliseconds(200))
                    .Select(sample => sample is null ? null : new ForestReading($"Под кронами {sample.CoverPercent:0.#}%",
                        sample.MeanHeightMetres is { } height ? $"Средняя высота крон · {height:0.#} м" : null))
                    .Catch<ForestReading?, Exception>(error => Observable.Return<ForestReading?>(new("Ошибка чтения слоя крон · " + error.Message, null)))
                    .ObserveOn(RxApp.MainThreadScheduler))
                .Switch().Subscribe(SetForest).DisposeWith(lifetime);
        }
        return lifetime;
    }

    private sealed record ForestReading(string Cover, string? Height);

    private void SetForest(ForestReading? reading)
    {
        if (_forest == reading)
        {
            return;
        }
        _forest = reading;
        this.RaisePropertyChanged(nameof(Canopy));
        this.RaisePropertyChanged(nameof(CanopyHeight));
    }

    private void Update(MapViewportState state, Navigator navigator)
    {
        GeoCoordinate center = Center(state);
        Coordinates = $"{Dms(center.Latitude, 'N', 'S')} {Dms(center.Longitude, 'E', 'W')}";
        // Ground distances at the centre, rather than Mercator's stretched map metres.
        double metresPerDip = state.Resolution * Math.Cos(center.Latitude * Math.PI / 180);
        Scale = "≈ 1:" + Math.Round(metresPerDip / NominalMetresPerDip).ToString("N0", Numbers);
        double target = metresPerDip * ScaleBarMaximumWidth;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double fraction = target / magnitude;
        double distance = (fraction >= 5 ? 5 : fraction >= 2 ? 2 : 1) * magnitude;
        BarWidth = distance / metresPerDip;
        Distance = distance >= 1000
            ? (distance / 1000).ToString("0.##", CultureInfo.InvariantCulture) + " км"
            : distance.ToString("0.##", CultureInfo.InvariantCulture) + " м";
        IReadOnlyList<double> resolutions = navigator.Resolutions;
        double minimumResolution = navigator.Limiter.Limit(navigator.Viewport with { Resolution = double.Epsilon },
            navigator.PanBounds, navigator.ZoomBounds).Resolution;
        Zoom = resolutions.Count < 2 || !double.IsFinite(minimumResolution) || minimumResolution <= double.Epsilon
            ? "—/—"
            : string.Create(CultureInfo.InvariantCulture,
                $"{Level(state.Resolution, resolutions):0.#}/{Level(minimumResolution, resolutions):0.#}");
    }

    private static double Level(double resolution, IReadOnlyList<double> resolutions)
    {
        int index = 0;
        while (index < resolutions.Count - 2 && resolution < resolutions[index + 1])
        {
            index++;
        }
        return index + Math.Log(resolutions[index] / resolution) / Math.Log(resolutions[index] / resolutions[index + 1]);
    }

    private static GeoCoordinate Center(MapViewportState state)
    {
        (double longitude, double latitude) = SphericalMercator.ToLonLat(state.CenterX, state.CenterY);
        return new(latitude, longitude);
    }

    private static string Dms(double degrees, char positive, char negative)
    {
        int totalSeconds = (int)Math.Round(Math.Abs(degrees) * 3600, MidpointRounding.AwayFromZero);
        return string.Create(CultureInfo.InvariantCulture,
            $"{totalSeconds / 3600}°{totalSeconds / 60 % 60:00}′{totalSeconds % 60:00}″{(degrees < 0 ? negative : positive)}");
    }

    private static async Task<ElevationReading> ReadElevationAsync(IElevationProvider? provider, GeoCoordinate center, CancellationToken token)
    {
        try
        {
            if (provider is not null)
            {
                IReadOnlyList<double?> heights = await provider.ReadAsync([center], token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (heights.Count == 1 && heights[0] is { } height && double.IsFinite(height)
                    && provider.Source is { } source)
                {
                    return new("↑ " + height.ToString("0", CultureInfo.InvariantCulture) + " м",
                        $"Высота поверхности в центре карты · {source.Name} · {source.VerticalDatum} · сетка {source.ResolutionMetres:0.#} м");
                }
            }
            return new("↑ —", "Высота поверхности в центре карты: нет данных DEM");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new("↑ —", "Ошибка чтения высоты поверхности: " + error.Message);
        }
    }

    private void SetElevation(ElevationReading reading)
    {
        Elevation = reading.Text;
        ElevationDescription = reading.Description;
    }

    private sealed record ElevationReading(string Text, string Description);
}
