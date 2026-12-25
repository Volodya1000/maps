using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Application;

public sealed record RouteDocument(IReadOnlyList<RouteDocumentEntry> Entries);

public sealed record RouteResultOrigin(string ApplicationVersion, string? PackageIdentity);

public sealed record RouteDocumentEntry(
    Guid Id,
    string? Name,
    DateTimeOffset AddedUtc,
    IReadOnlyList<Waypoint> Points,
    RoutingOptions Options,
    IReadOnlyList<RouteAlternative> Alternatives,
    Guid? SelectedAlternativeId,
    string? Description = null,
    RouteResultOrigin? Origin = null)
{
    public const double RequiredWaypointToleranceMetres = 0.01;
    public bool HasResult => Alternatives.Count > 0;

    public SavedRoute ToSnapshot() => new(Id, Name, AddedUtc, Points, Alternatives,
        SelectedAlternativeId ?? Guid.Empty, Options);

    public static RouteDocumentEntry FromSnapshot(SavedRoute snapshot, RouteResultOrigin? origin) =>
        new(snapshot.Id, snapshot.Name, snapshot.AddedUtc, snapshot.Points, snapshot.Options,
            snapshot.Alternatives, snapshot.SelectedAlternativeId, Origin: origin);

    public void Validate()
    {
        SavedRoute.ValidatePoints(Points);
        if (WaypointSequence.FindCoincidentNeighbor(Points) is { } coincident)
        {
            throw new ArgumentException($"Route.Points[{coincident}].Coordinate={Points[coincident].Coordinate}: соседние точки должны отличаться.");
        }
        Options.Validate();
        if (Id == Guid.Empty || AddedUtc == default || AddedUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException($"Route.Id={Id}, AddedUtc={AddedUtc:O}: требуется ID и дата UTC.");
        }
        if (HasResult)
        {
            ToSnapshot().Validate();
            foreach (RouteAlternative route in Alternatives)
            {
                if (route.Geometry[0].DistanceTo(Points[0].Coordinate) > RequiredWaypointToleranceMetres
                    || route.Geometry[^1].DistanceTo(Points[^1].Coordinate) > RequiredWaypointToleranceMetres)
                {
                    throw new ArgumentException($"RouteAlternative.Id={route.Id}: начало и конец геометрии должны совпадать с точками маршрута.");
                }
                int vertex = 0;
                for (int point = 0; point < Points.Count; point++)
                {
                    while (vertex < route.Geometry.Count
                        && route.Geometry[vertex].DistanceTo(Points[point].Coordinate) > RequiredWaypointToleranceMetres)
                    {
                        vertex++;
                    }
                    if (vertex == route.Geometry.Count)
                    {
                        throw new ArgumentException($"RouteAlternative.Id={route.Id}, Points[{point}].Coordinate={Points[point].Coordinate}: обязательные точки должны присутствовать в геометрии в исходном порядке (допуск {RequiredWaypointToleranceMetres} м).");
                    }
                    vertex++;
                }
            }
        }
        else if (SelectedAlternativeId is not null)
        {
            throw new ArgumentException($"Route.SelectedAlternativeId={SelectedAlternativeId}: без расчёта выбранный вариант отсутствует.");
        }
    }
}

public interface IRouteDocumentCodec
{
    Task<RouteDocument> ReadAsync(Stream stream, CancellationToken cancellationToken);
    Task WriteAsync(Stream stream, RouteDocument document, CancellationToken cancellationToken);
}

public sealed record OpenedRouteFile(string FileName, RouteDocument Document);

public interface IRouteFileService
{
    Task<OpenedRouteFile?> OpenAsync();
    Task<bool> SaveAsync(RouteDocument document);
}
