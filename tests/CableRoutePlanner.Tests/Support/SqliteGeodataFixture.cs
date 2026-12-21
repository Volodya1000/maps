using System.Security.Cryptography;
using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;
using NetTopologySuite.IO;

namespace CableRoutePlanner.Tests;

internal sealed class SqliteGeodataFixture : IDisposable
{
    private static readonly double[] SyntheticBounds = [27.0, 54.0, 27.006, 54.006];
    private readonly TemporaryDirectory _directory = new();
    public string DirectoryPath => _directory.DirectoryPath;
    public SqliteGeodataRepository Repository { get; }

    public SqliteGeodataFixture(params MapFeature[] features)
        : this(features, null)
    {
    }

    public SqliteGeodataFixture(IReadOnlyList<MapFeature> features, int? displayLod,
        GeoCoverage? coverage = null, string regionId = "synthetic-test-only", GeoBounds? bounds = null, int schemaVersion = 2,
        IReadOnlyList<MapTrail>? trails = null)
    {
        try
        {
            string database = Path.Combine(DirectoryPath, "geodata.sqlite");
            CreateDatabase(database, features, displayLod, schemaVersion, trails);
            using FileStream input = File.OpenRead(database);
            string checksum = Convert.ToHexString(SHA256.HashData(input));
            File.WriteAllText(Path.Combine(DirectoryPath, "manifest.json"), JsonSerializer.Serialize(new
            {
                schema_version = schemaVersion,
                coordinate_system = "EPSG:4326",
                database_sha256 = checksum,
                bounds = bounds is { } area ? new[] { area.West, area.South, area.East, area.North } : SyntheticBounds,
                region_id = regionId,
                attribution = "test",
                status = "synthetic fixture",
                coverage_boundary = coverage?.Boundary.Select(point => new[] { point.Longitude, point.Latitude }).ToArray()
            }));
            Repository = new SqliteGeodataRepository(DirectoryPath);
        }
        catch
        {
            _directory.Dispose();
            throw;
        }
    }

    private static void CreateDatabase(string path, IEnumerable<MapFeature> features, int? displayLod, int schemaVersion,
        IReadOnlyList<MapTrail>? trails)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE features(id INTEGER PRIMARY KEY, kind TEXT, wkb BLOB, name TEXT, approval_id TEXT);
            CREATE VIRTUAL TABLE feature_index USING rtree(id,minx,maxx,miny,maxy);
            CREATE TABLE display_features(id INTEGER PRIMARY KEY, kind TEXT, wkb BLOB, name TEXT, lod INTEGER);
            CREATE VIRTUAL TABLE display_index USING rtree(id,minx,maxx,miny,maxy);
            """;
        command.ExecuteNonQuery();
        if (schemaVersion >= 3)
        {
            command.CommandText = "CREATE TABLE underpass_roads(candidate_id INTEGER,road_id INTEGER,tunnel_osm_id TEXT,road_osm_id TEXT)";
            command.ExecuteNonQuery();
        }
        using SqliteTransaction transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        foreach (MapFeature feature in features)
        {
            NetTopologySuite.Geometries.Envelope envelope = new WKBReader().Read(feature.Wkb).EnvelopeInternal;
            command.Parameters.Clear();
            command.CommandText = """
                INSERT INTO features VALUES($id,$kind,$wkb,$name,$approval);
                INSERT INTO feature_index VALUES($id,$west,$east,$south,$north);
                """;
            if (displayLod.HasValue)
            {
                command.CommandText += """
                    INSERT INTO display_features VALUES($id,$kind,$wkb,$name,$lod);
                    INSERT INTO display_index VALUES($id,$west,$east,$south,$north);
                    """;
                command.Parameters.AddWithValue("$lod", displayLod.Value);
            }
            command.Parameters.AddWithValue("$id", feature.Id);
            command.Parameters.AddWithValue("$kind", feature.Kind.ToString());
            command.Parameters.AddWithValue("$wkb", feature.Wkb);
            command.Parameters.AddWithValue("$name", feature.Name);
            command.Parameters.AddWithValue("$approval", (object?)feature.ApprovalId ?? DBNull.Value);
            command.Parameters.AddWithValue("$west", envelope.MinX);
            command.Parameters.AddWithValue("$east", envelope.MaxX);
            command.Parameters.AddWithValue("$south", envelope.MinY);
            command.Parameters.AddWithValue("$north", envelope.MaxY);
            command.ExecuteNonQuery();
            if (schemaVersion >= 3 && feature.UnderpassRoadIds is { } roads)
            {
                foreach (long road in roads)
                {
                    command.Parameters.Clear();
                    command.CommandText = "INSERT INTO underpass_roads VALUES($candidate,$road,'way/1','way/2')";
                    command.Parameters.AddWithValue("$candidate", feature.Id);
                    command.Parameters.AddWithValue("$road", road);
                    command.ExecuteNonQuery();
                }
            }
            if (schemaVersion >= 3 && feature.UnderpassTopology is { } topology)
            {
                command.Parameters.Clear();
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS underpass_topology(candidate_id INTEGER PRIMARY KEY,network_id INTEGER,node_ids TEXT,entrance_node_ids TEXT);
                    INSERT INTO underpass_topology VALUES($candidate,$network,$nodes,$entrances);
                    """;
                command.Parameters.AddWithValue("$candidate", feature.Id);
                command.Parameters.AddWithValue("$network", topology.NetworkId);
                command.Parameters.AddWithValue("$nodes", JsonSerializer.Serialize(topology.NodeIds));
                command.Parameters.AddWithValue("$entrances", JsonSerializer.Serialize(topology.EntranceNodeIds));
                command.ExecuteNonQuery();
            }
            if (schemaVersion >= 3 && feature.UnderpassRoofEntranceNodeIds is { } roofEntrances)
            {
                foreach (long node in roofEntrances)
                {
                    command.Parameters.Clear();
                    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS underpass_roof_entrances(roof_id INTEGER,node_id INTEGER,PRIMARY KEY(roof_id,node_id));
                        INSERT INTO underpass_roof_entrances VALUES($roof,$node);
                        """;
                    command.Parameters.AddWithValue("$roof", feature.Id);
                    command.Parameters.AddWithValue("$node", node);
                    command.ExecuteNonQuery();
                }
            }
            if (schemaVersion >= 3 && feature.UnderpassElevatedRoofNetworkIds is { } roofNetworks)
            {
                foreach (long network in roofNetworks)
                {
                    command.Parameters.Clear();
                    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS underpass_elevated_roof_networks(roof_id INTEGER,network_id INTEGER,PRIMARY KEY(roof_id,network_id));
                        INSERT INTO underpass_elevated_roof_networks VALUES($roof,$network);
                        """;
                    command.Parameters.AddWithValue("$roof", feature.Id);
                    command.Parameters.AddWithValue("$network", network);
                    command.ExecuteNonQuery();
                }
            }
        }

        if (trails is not null)
        {
            command.CommandText = "CREATE VIRTUAL TABLE map_trails USING rtree(osm_way_id,minx,maxx,miny,maxy,+wkb)";
            command.ExecuteNonQuery();
            foreach (MapTrail trail in trails)
            {
                NetTopologySuite.Geometries.Envelope envelope = new WKBReader().Read(trail.Wkb).EnvelopeInternal;
                command.Parameters.Clear();
                command.CommandText = "INSERT INTO map_trails VALUES($way,$west,$east,$south,$north,$wkb)";
                command.Parameters.AddWithValue("$way", trail.OsmWayId);
                command.Parameters.AddWithValue("$west", envelope.MinX);
                command.Parameters.AddWithValue("$east", envelope.MaxX);
                command.Parameters.AddWithValue("$south", envelope.MinY);
                command.Parameters.AddWithValue("$north", envelope.MaxY);
                command.Parameters.AddWithValue("$wkb", trail.Wkb);
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    public void Dispose() => _directory.Dispose();
}
