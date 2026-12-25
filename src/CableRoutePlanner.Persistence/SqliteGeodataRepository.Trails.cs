using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    public Task<IReadOnlyList<MapTrail>> QueryTrailsAsync(GeoBounds bounds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_tables.Value.Contains("map_trails"))
        {
            return Task.FromResult<IReadOnlyList<MapTrail>>([]);
        }

        return Task.Run<IReadOnlyList<MapTrail>>(() =>
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT osm_way_id,wkb FROM map_trails
                WHERE minx <= $east AND maxx >= $west AND miny <= $north AND maxy >= $south
                ORDER BY osm_way_id
                """;
            command.Parameters.AddWithValue("$east", bounds.East);
            command.Parameters.AddWithValue("$west", bounds.West);
            command.Parameters.AddWithValue("$north", bounds.North);
            command.Parameters.AddWithValue("$south", bounds.South);
            using SqliteDataReader reader = command.ExecuteReader();
            List<MapTrail> trails = [];
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                trails.Add(new(reader.GetInt64(0), (byte[])reader[1]));
            }
            return trails;
        }, cancellationToken);
    }
}
