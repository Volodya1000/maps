using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace CableRoutePlanner.Tests;

internal static class SatelliteFixture
{
    public static void Create(string directory, string? scheme = null, string format = "png",
        string attribution = "© Synthetic", byte[]? image = null, int zoom = 13)
    {
        using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "satellite.mbtiles"),
            Pooling = false
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        // The test map centre lies in XYZ 13/4710/2630. Store its TMS counterpart by default.
        command.CommandText = """
            CREATE TABLE metadata(name TEXT PRIMARY KEY, value TEXT);
            INSERT INTO metadata VALUES ('format', $format), ('attribution', $attribution);
            INSERT INTO metadata SELECT 'scheme', $scheme WHERE $scheme IS NOT NULL;
            CREATE TABLE tiles(zoom_level INTEGER, tile_column INTEGER, tile_row INTEGER, tile_data BLOB,
                               PRIMARY KEY (zoom_level, tile_column, tile_row));
            INSERT INTO tiles VALUES ($zoom, 4710, $row, $image);
            """;
        command.Parameters.AddWithValue("$format", format);
        command.Parameters.AddWithValue("$attribution", attribution);
        command.Parameters.AddWithValue("$scheme", scheme is null ? DBNull.Value : scheme);
        command.Parameters.AddWithValue("$zoom", zoom);
        command.Parameters.AddWithValue("$row", scheme == "xyz" ? 2630 : 5561);
        command.Parameters.AddWithValue("$image", image ?? Image(SKEncodedImageFormat.Png));
        command.ExecuteNonQuery();
    }

    public static byte[] Image(SKEncodedImageFormat format, int size = 256)
    {
        using SKBitmap bitmap = new(size, size);
        bitmap.Erase(SKColors.Magenta);
        using SKData image = bitmap.Encode(format, 100);
        return image.ToArray();
    }
}
