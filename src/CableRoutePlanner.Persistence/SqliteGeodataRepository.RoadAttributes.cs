using System.Text.Json;
using System.Globalization;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    private void ValidateRoadAttributesTable()
    {
        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT feature_id,source_id,geometry_direction,surface,surface_value,direction,
                    lanes_total,lanes_forward,lanes_backward,lanes_centre,conflicts,source_tags
                FROM road_attributes LIMIT 0
                """;
            using SqliteDataReader reader = command.ExecuteReader();
        }
        catch (SqliteException error)
        {
            throw new PlanningException("Расширение road_attributes v1: таблица отсутствует или повреждена.", error);
        }
    }

    private static RoadAttributes ReadRoadAttributes(SqliteDataReader reader)
    {
        long featureId = reader.GetInt64(0);
        try
        {
            string sourceId = reader.GetString(6);
            if (!sourceId.StartsWith("way/", StringComparison.Ordinal)
                || !long.TryParse(sourceId.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out long wayId) || wayId <= 0
                || reader.GetString(7) != "osm-way")
            {
                throw new JsonException("source_id/geometry_direction");
            }
            RoadSurface surface = ReadEnum<RoadSurface>(reader.GetString(8));
            RoadDirection direction = ReadEnum<RoadDirection>(reader.GetString(10));
            int? total = Count(11, 1);
            int? forward = Count(12, 0);
            int? backward = Count(13, 0);
            int? centre = Count(14, 0);
            string[] conflicts = JsonSerializer.Deserialize<string[]>(reader.GetString(15))
                ?? throw new JsonException("conflicts=null");
            if (conflicts.Any(string.IsNullOrWhiteSpace))
            {
                throw new JsonException("conflicts[]");
            }
            string sourceTags = reader.GetString(16);
            using JsonDocument tags = JsonDocument.Parse(sourceTags);
            if (tags.RootElement.ValueKind != JsonValueKind.Object
                || tags.RootElement.EnumerateObject().Any(tag => tag.Value.ValueKind != JsonValueKind.String))
            {
                throw new JsonException("source_tags");
            }
            string? surfaceValue = reader.IsDBNull(9) ? null : reader.GetString(9);
            ValidateSurfaceEvidence(surface, surfaceValue, tags.RootElement, conflicts);
            return new(sourceId, surface, surfaceValue, direction,
                total, forward, backward, centre, Array.AsReadOnly(conflicts), sourceTags);
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidCastException
            or FormatException or OverflowException or JsonException)
        {
            throw new PlanningException($"Расширение road_attributes v1: feature_id={featureId}: неверные или отсутствующие атрибуты дороги.", error);
        }

        int? Count(int ordinal, int minimum)
        {
            if (reader.IsDBNull(ordinal))
            {
                return null;
            }
            if (reader.GetFieldType(ordinal) != typeof(long))
            {
                throw new JsonException($"lane count at {ordinal}: expected integer");
            }
            long value = reader.GetInt64(ordinal);
            return value >= minimum && value <= 99 ? (int)value : throw new JsonException($"lane count={value}");
        }
    }

    // Validate the producer's declared evidence without supplying missing values or
    // reinterpreting an unknown surface as a permission. Normalization belongs to Python.
    private static void ValidateSurfaceEvidence(RoadSurface surface, string? value, JsonElement tags, string[] conflicts)
    {
        string? source = tags.TryGetProperty("surface", out JsonElement tag)
            ? tag.GetString()!.Trim() : null;
        if (source?.Length == 0)
        {
            source = null;
        }
        bool compound = value?.IndexOfAny([';', '|', '/']) >= 0;
        bool agrees = surface switch
        {
            RoadSurface.Dirt => value is "ground" or "dirt" or "earth",
            RoadSurface.Sand => value == "sand",
            RoadSurface.Asphalt => value == "asphalt",
            RoadSurface.Unknown => value is null or "unknown",
            RoadSurface.Conflict => compound && conflicts.Contains("surface", StringComparer.Ordinal),
            RoadSurface.Other => value is not (null or "unknown" or "ground" or "dirt" or "earth" or "sand" or "asphalt") && !compound,
            _ => false
        };
        if (!string.Equals(source, value, StringComparison.OrdinalIgnoreCase) || !agrees
            || surface != RoadSurface.Conflict && conflicts.Contains("surface", StringComparer.Ordinal))
        {
            throw new JsonException("surface/surface_value/source_tags/conflicts disagree");
        }
    }

    private static T ReadEnum<T>(string value) where T : struct, Enum =>
        Enum.TryParse(value, out T result) && Enum.IsDefined(typeof(T), result)
        && value == result.ToString() ? result : throw new JsonException($"{typeof(T).Name}={value}");
}
