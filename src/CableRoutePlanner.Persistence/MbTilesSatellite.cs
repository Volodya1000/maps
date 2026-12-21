using CableRoutePlanner.Application;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed class MbTilesSatellite : ISatelliteTiles
{
    private const int MaximumSupportedZoom = 19;
    private const int MaximumTileBytes = 1024 * 1024;
    private readonly string _connectionString;
    private readonly bool _xyz;

    public SatelliteTileSet? Info { get; }

    public MbTilesSatellite(string directory)
    {
        string path = Path.Combine(directory, "satellite.mbtiles");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
        if (!File.Exists(path))
        {
            return;
        }
        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            (Info, _xyz) = ReadCatalogue(connection);
        }
        catch (SqliteException error)
        {
            Console.WriteLine($"CRP_SATELLITE_UNAVAILABLE sqlite={error.SqliteErrorCode}");
        }
    }

    private static (SatelliteTileSet? Info, bool Xyz) ReadCatalogue(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, value FROM metadata
            WHERE name IN ('format', 'scheme', 'attribution')
            LIMIT 4
            """;
        Dictionary<string, string> metadata = new(StringComparer.Ordinal);
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader[1] is not string value || !metadata.TryAdd(reader.GetString(0), value.Trim()))
                {
                    return default;
                }
            }
        }
        string scheme = metadata.GetValueOrDefault("scheme", "tms");
        if (scheme is not ("tms" or "xyz") || metadata.GetValueOrDefault("format") is not ("png" or "jpg" or "jpeg")
            || metadata.GetValueOrDefault("attribution") is not { Length: > 0 and <= 120 } attribution
            || attribution.Any(char.IsControl) || attribution.Contains('<'))
        {
            return default;
        }

        // Independent index seeks avoid a full scan of a multi-gigabyte package.
        command.CommandText = """
            SELECT zoom_level, (SELECT max(zoom_level) FROM tiles),
                   tile_column, tile_row, length(tile_data)
            FROM tiles ORDER BY zoom_level LIMIT 1
            """;
        using SqliteDataReader bounds = command.ExecuteReader();
        if (!bounds.Read() || bounds[0] is not long minimum || bounds[1] is not long maximum
            || minimum < 0 || maximum > MaximumSupportedZoom || minimum > maximum)
        {
            return default;
        }
        return (new SatelliteTileSet((int)minimum, (int)maximum, attribution), scheme == "xyz");
    }

    public byte[]? ReadTile(int zoom, int column, int row)
    {
        if (Info is null || zoom < Info.MinimumZoom || zoom > Info.MaximumZoom)
        {
            return null;
        }
        int side = 1 << zoom;
        if (column < 0 || column >= side || row < 0 || row >= side)
        {
            return null;
        }

        try
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT tile_data FROM tiles
                WHERE zoom_level = $zoom AND tile_column = $column AND tile_row = $row
                  AND typeof(tile_data) = 'blob' AND length(tile_data) BETWEEN 1 AND $limit
                LIMIT 1
                """;
            command.Parameters.AddWithValue("$zoom", zoom);
            command.Parameters.AddWithValue("$column", column);
            command.Parameters.AddWithValue("$row", _xyz ? row : side - 1 - row);
            command.Parameters.AddWithValue("$limit", MaximumTileBytes);
            return command.ExecuteScalar() as byte[];
        }
        catch (SqliteException error)
        {
            Console.WriteLine($"CRP_SATELLITE_TILE_UNAVAILABLE sqlite={error.SqliteErrorCode}");
            return null;
        }
    }
}
