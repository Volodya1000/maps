using CableRoutePlanner.Application;
using Microsoft.Extensions.DependencyInjection;

namespace CableRoutePlanner.Persistence;

public static class PersistenceServiceCollectionExtensions
{
    public static IServiceCollection AddPersistence(
        this IServiceCollection services,
        string dataDirectory,
        string settingsPath,
        string? elevationTemporaryDirectory = null,
        string? satelliteDirectory = null)
    {
        services.AddSingleton<IGeodataRepository>(provider => new SqliteGeodataRepository(dataDirectory, provider.GetService<ICanopyForestGeometry>()));
        services.AddSingleton<ISatelliteTiles>(_ => new MbTilesSatellite(satelliteDirectory ?? dataDirectory));
        services.AddSingleton<IPlaceSearch>(_ => new SqlitePlaceSearch(dataDirectory));
        services.AddSingleton<IElevationProvider>(_ => File.Exists(Path.Combine(dataDirectory, "elevation", "index.json"))
            ? new TiledElevationProvider(dataDirectory, elevationTemporaryDirectory)
            : new SqliteElevationProvider(dataDirectory, elevationTemporaryDirectory));
        services.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore(settingsPath));
        services.AddSingleton<IForestDisplaySettings>(_ => new JsonForestDisplaySettings(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "forest-display.json")));
        services.AddSingleton<ILocationPreferencesStore>(_ => new JsonLocationPreferencesStore(
            Path.Combine(dataDirectory, "location-settings.json")));
        services.AddSingleton<ITrackingSessionStore>(_ => new JsonTrackingSessionStore(
            Path.Combine(dataDirectory, "tracking-session.json")));
        services.AddSingleton<ISavedRouteStore>(_ => new JsonSavedRouteStore(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "saved-routes.json")));
        return services;
    }
}
