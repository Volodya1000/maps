using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    public MapPreviewImage? Overview => _overview.Value;

    private HashSet<string> ReadTableNames()
    {
        using SqliteConnection connection = new(_connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        using SqliteDataReader reader = command.ExecuteReader();
        HashSet<string> names = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private MapPreviewImage? ReadOverview()
    {
        if (!_tables.Value.Contains("map_overview"))
        {
            return null;
        }
        using SqliteConnection connection = new(_connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT png FROM map_overview";
        return command.ExecuteScalar() is byte[] bytes ? new(Info.Bounds, bytes) : null;
    }

    public Task<IReadOnlyList<MapPreviewImage>> QueryPreviewsAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<MapPreviewImage>>(() =>
        {
            if (!_tables.Value.Contains("regional_previews"))
            {
                return [];
            }
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT west,south,east,north,png FROM regional_previews WHERE
                west < $east AND south < $north AND east > $west AND north > $south
                """;
            command.Parameters.AddWithValue("$east", bounds.East);
            command.Parameters.AddWithValue("$west", bounds.West);
            command.Parameters.AddWithValue("$north", bounds.North);
            command.Parameters.AddWithValue("$south", bounds.South);
            using SqliteDataReader reader = command.ExecuteReader();
            List<MapPreviewImage> images = [];
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                images.Add(new(new(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3)),
                    (byte[])reader[4]));
            }
            return images;
        }, cancellationToken);
}
