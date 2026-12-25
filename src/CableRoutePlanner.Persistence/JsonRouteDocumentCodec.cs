using System.Text.Json;
using System.Text.Json.Nodes;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;

namespace CableRoutePlanner.Persistence;

public sealed class JsonRouteDocumentCodec : IRouteDocumentCodec
{
    public const int MaximumFileBytes = 32 * 1024 * 1024;
    public const int MaximumRoutes = 1000;
    private const string DocumentFormat = "CableRoutePlanner";
    private const int DocumentVersion = 1;
    private static readonly JsonSerializerOptions SnapshotOptions = CreateOptions();
    private static readonly JsonSerializerOptions FileOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public async Task<RouteDocument> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] block = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(block, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaximumFileBytes)
            {
                throw new JsonException($"File.Length>{MaximumFileBytes}: превышен размер файла маршрутов.");
            }
            await buffer.WriteAsync(block.AsMemory(0, read), cancellationToken);
        }
        buffer.Position = 0;
        try
        {
            using JsonDocument json = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
            JsonElement root = json.RootElement;
            RouteDocument document;
            if (root.ValueKind == JsonValueKind.Array)
            {
                document = new(root.EnumerateArray().Select(ReadLegacy).ToArray());
            }
            else
            {
                if (root.GetProperty("format").GetString() != DocumentFormat || root.GetProperty("version").GetInt32() != DocumentVersion)
                {
                    throw new JsonException("File.format/version: неподдерживаемый формат или версия документа.");
                }
                document = new(root.GetProperty("routes").EnumerateArray().Select(ReadEntry).ToArray());
            }
            Validate(document);
            return document;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new JsonException("Некорректное поле файла маршрутов: " + error.Message, error);
        }
    }

    public async Task WriteAsync(Stream stream, RouteDocument document, CancellationToken cancellationToken)
    {
        Validate(document);
        EntryPayload[] entries = document.Entries.Select(entry => new EntryPayload(
            entry.Id, entry.Name, entry.AddedUtc,
            entry.Points.Select(point => new PointPayload(point.Id, point.Coordinate.Latitude, point.Coordinate.Longitude)).ToArray(),
            FileRoutingOptions.From(entry.Options), entry.Description, entry.Origin,
            entry.HasResult ? SavedRouteJsonSchema.CurrentVersion : null,
            entry.HasResult ? JsonSerializer.SerializeToElement(entry.ToSnapshot(), SnapshotOptions) : null)).ToArray();
        using MemoryStream encoded = new();
        await JsonSerializer.SerializeAsync(encoded, new FilePayload(DocumentFormat, DocumentVersion, entries), FileOptions, cancellationToken);
        if (encoded.Length > MaximumFileBytes)
        {
            throw new JsonException($"File.Length={encoded.Length}: максимум {MaximumFileBytes} байт.");
        }
        encoded.Position = 0;
        await encoded.CopyToAsync(stream, cancellationToken);
    }

    private static RouteDocumentEntry ReadEntry(JsonElement value)
    {
        JsonElement options = value.GetProperty("options");
        RoutingOptions routing = new(
            options.GetProperty("cellSizeMetres").GetDouble(), options.GetProperty("maxNodes").GetInt32(),
            options.GetProperty("reserveFraction").GetDouble(), true,
            options.GetProperty("maxRouteLengthMetres").GetDouble(),
            options.GetProperty("allowExperimentalPedestrianUnderpasses").GetBoolean());
        Waypoint[] points = value.GetProperty("points").EnumerateArray().Select(point => new Waypoint(
            point.GetProperty("id").GetGuid(), new(point.GetProperty("lat").GetDouble(), point.GetProperty("lon").GetDouble()))).ToArray();
        RouteResultOrigin? origin = value.GetProperty("origin").Deserialize<RouteResultOrigin>(FileOptions);
        RouteDocumentEntry entry = new(value.GetProperty("id").GetGuid(), value.GetProperty("name").GetString(),
            value.GetProperty("addedUtc").GetDateTimeOffset(), points, routing, [], null,
            value.GetProperty("description").GetString(), origin);
        JsonElement result = value.GetProperty("result");
        if (result.ValueKind == JsonValueKind.Null)
        {
            return entry;
        }
        JsonObject envelope = new()
        {
            ["Version"] = value.GetProperty("resultVersion").GetInt32(),
            ["Routes"] = new JsonArray(JsonNode.Parse(result.GetRawText()))
        };
        using JsonDocument snapshotFile = JsonDocument.Parse(envelope.ToJsonString());
        SavedRouteJsonSchema.Validate(snapshotFile.RootElement);
        SavedRoute snapshot = result.Deserialize<SavedRoute>(SnapshotOptions) ?? throw new JsonException("Route.result=null");
        snapshot = SavedRouteElevation.Restore(snapshot, result.GetProperty("Alternatives"), SnapshotOptions);
        if (snapshot.Id != entry.Id || snapshot.Name != entry.Name || snapshot.AddedUtc != entry.AddedUtc
            || !snapshot.Points.SequenceEqual(points) || snapshot.Options with { PreferOverheadGasCrossings = true } != routing)
        {
            throw new JsonException($"Route.Id={entry.Id}: результат противоречит исходным точкам или параметрам.");
        }
        return entry with { Alternatives = snapshot.Alternatives, SelectedAlternativeId = snapshot.SelectedAlternativeId };
    }

    private static RouteDocumentEntry ReadLegacy(JsonElement value)
    {
        Waypoint[] points = value.GetProperty("points").EnumerateArray().Select(point => new Waypoint(Guid.NewGuid(),
            new(point.GetProperty("lat").GetDouble(), point.GetProperty("lon").GetDouble()))).ToArray();
        return new(Guid.NewGuid(), value.GetProperty("name").GetString(), DateTimeOffset.UtcNow, points,
            new(CellSizeMetres: value.GetProperty("cellSizeMetres").GetDouble(),
                AllowExperimentalPedestrianUnderpasses: value.GetProperty("underpasses").GetBoolean()), [], null,
            value.TryGetProperty("expected", out JsonElement expected) ? expected.GetString() : null);
    }

    private static void Validate(RouteDocument document)
    {
        if (document.Entries.Count is < 1 or > MaximumRoutes)
        {
            throw new JsonException($"File.routes.Count={document.Entries.Count}: требуется от 1 до {MaximumRoutes} маршрутов.");
        }
        foreach (RouteDocumentEntry entry in document.Entries)
        {
            entry.Validate();
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions options = new();
        options.Converters.Add(new GeoCoordinateJsonConverter());
        return options;
    }

    private sealed record FilePayload(string Format, int Version, EntryPayload[] Routes);
    private sealed record PointPayload(Guid Id, double Lat, double Lon);
    private sealed record EntryPayload(Guid Id, string? Name, DateTimeOffset AddedUtc, PointPayload[] Points,
        FileRoutingOptions Options, string? Description, RouteResultOrigin? Origin, int? ResultVersion, JsonElement? Result);
    private sealed record FileRoutingOptions(double CellSizeMetres, int MaxNodes, double ReserveFraction,
        double MaxRouteLengthMetres, bool AllowExperimentalPedestrianUnderpasses)
    {
        public static FileRoutingOptions From(RoutingOptions options) => new(options.CellSizeMetres, options.MaxNodes,
            options.ReserveFraction, options.MaxRouteLengthMetres, options.AllowExperimentalPedestrianUnderpasses);
    }
}
