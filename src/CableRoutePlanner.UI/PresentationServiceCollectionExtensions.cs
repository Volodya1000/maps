using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.UI.MapAdapters;
using CableRoutePlanner.UI.Views;
using CableRoutePlanner.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReactiveUI;

namespace CableRoutePlanner.UI;

public static class PresentationServiceCollectionExtensions
{
    public static IServiceCollection AddPresentation(
        this IServiceCollection services,
        Func<IProgress<string>, CancellationToken, Task>? prepareData = null,
        IClipboardService? clipboard = null)
    {
        if (clipboard is null)
        {
            services.AddSingleton<IClipboardService, AvaloniaClipboardService>();
        }
        else
        {
            services.AddSingleton(clipboard);
        }
        services.TryAddSingleton<ILocationService>(_ => new DisabledLocationService());
        services.TryAddSingleton<IHeadingService>(_ => new DisabledHeadingService());
        services.AddSingleton<ILocationController, LocationController>();
        services.AddSingleton<TrackingViewModel>();
        services.AddSingleton<ITrackingViewModel>(provider => provider.GetRequiredService<TrackingViewModel>());
        services.AddSingleton<IScreen, NavigationHost>();
        services.AddSingleton<IMapAreaLoader, MapAreaLoader>();
        services.AddSingleton<IRouteCalculationService>(provider => new RouteCalculationService(
            provider.GetRequiredService<IPlanningSession>(),
            provider.GetRequiredService<ISettingsStore>(),
            () => provider.GetRequiredService<IGeodataRepository>().Info.Bounds));
        services.AddSingleton<PlaceSearchViewModel>();
        services.AddSingleton<MapViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<SavedRoutesViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<Func<Mapsui.UI.Avalonia.MapControl, GeoBounds, IMapAdapter>>(
            provider => (control, bounds) => new MapsuiMapAdapter(
                control,
                bounds,
                provider.GetRequiredService<IGeodataRepository>(),
                provider.GetService<ISatelliteTiles>()));
        services.AddTransient<MapView>();
        services.AddTransient<SettingsView>();
        services.AddTransient<SavedRoutesView>();
        services.AddTransient<ShellView>();
        services.AddSingleton<Func<MapView>>(provider => () => provider.GetRequiredService<MapView>());
        services.AddSingleton<Func<SettingsView>>(provider => () => provider.GetRequiredService<SettingsView>());
        services.AddSingleton<Func<ShellView>>(provider => () => provider.GetRequiredService<ShellView>());
        services.AddSingleton<Func<SavedRoutesView>>(provider => () => provider.GetRequiredService<SavedRoutesView>());
        services.AddSingleton<TypedViewLocator>();
        services.AddSingleton(provider => new StartupLoader(
            prepareData,
            () =>
            {
                // Open both catalogues on StartupLoader's worker before creating the views.
                _ = provider.GetService<ISatelliteTiles>();
                return provider.GetRequiredService<IGeodataRepository>();
            }));
        services.AddSingleton<StartupViewModel>(provider =>
            new StartupViewModel((progress, ct) => provider.GetRequiredService<StartupLoader>()
                .LoadAsync(progress, () => provider.GetRequiredService<ShellViewModel>(), ct)));
        services.AddTransient<StartupView>();
        return services;
    }

    public static void ConfigureApplication(
        PlannerApplication app,
        IServiceProvider services,
        string dataDirectory)
    {
        app.ServiceLifetime = services as IDisposable;
        app.DataDirectory = dataDirectory;
        app.ContentFactory = () => services.GetRequiredService<StartupView>();
    }
}
