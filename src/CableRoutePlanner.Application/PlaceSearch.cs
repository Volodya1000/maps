using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Application;

public enum PlaceKind
{
    Settlement,
    Street,
    House
}

public enum PlaceSearchAvailability
{
    Available,
    MissingIndex,
    UnsupportedIndex
}

public sealed record PlaceSearchResult(
    string SourceId,
    PlaceKind Kind,
    string Name,
    string Context,
    string HouseNumber,
    byte[] Wkb,
    GeoBounds Bounds,
    GeoCoordinate Coordinate,
    string Anchor);

public sealed record PlaceSearchResponse(
    PlaceSearchAvailability Availability,
    IReadOnlyList<PlaceSearchResult> Results);

public interface IPlaceSearch
{
    Task<PlaceSearchResponse> SearchAsync(string query, CancellationToken cancellationToken);
}

public static class PlaceSearchLimits
{
    public const int QueryLength = 160;
    public const int QueryTokens = 12;
    public const int CandidateCount = 100;
    public const int ResultCount = 20;
}
