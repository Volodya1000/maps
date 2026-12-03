using System.Globalization;
using CableRoutePlanner.Application;

namespace CableRoutePlanner.ViewModels;

public static class PlaceSearchDistance
{
    // Matches Android's freshness window; the timestamp is checked again while results remain visible.
    public static TimeSpan MaximumFixAge { get; } = TimeSpan.FromSeconds(30);

    public static string Format(bool supported, LocationServiceState state, LocationMeasurement? measurement,
        PlaceSearchResult result, DateTimeOffset now)
    {
        if (!supported || !state.IsEnabled || state.SystemLocation != SystemLocationState.Enabled
            || state.Permission is not (LocationPermissionState.Fine or LocationPermissionState.Approximate)
            || state.FixState != LocationFixState.Fresh || measurement is null
            || !double.IsFinite(measurement.AccuracyMetres) || measurement.AccuracyMetres < 0
            || now < measurement.TimestampUtc || now - measurement.TimestampUtc > MaximumFixAge)
        {
            return "";
        }

        double metres = measurement.Coordinate.DistanceTo(result.Coordinate);
        return string.Create(CultureInfo.CurrentCulture, $"≈ {metres:N0} м по прямой · {result.Anchor}");
    }
}
