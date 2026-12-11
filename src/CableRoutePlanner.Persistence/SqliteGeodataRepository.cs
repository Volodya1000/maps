using System.Security.Cryptography;
using System.Text.Json;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository : IGeodataRepository, IMapPreviewRepository
{
    private const int ChecksumBufferBytes = 128 * 1024;
    private static readonly Lazy<GeoCoverage> BelarusCoverage = new(() =>
    {
        using Stream stream = typeof(SqliteGeodataRepository).Assembly
            .GetManifestResourceStream("CableRoutePlanner.Persistence.BelarusCoverage.json")
            ?? throw new InvalidOperationException("Embedded Belarus coverage is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        return ReadCoverage(document.RootElement);
    });
    private readonly string _connectionString;

    private readonly int _schemaVersion;
    private readonly bool _hasRoadAttributes;
    private readonly bool _hasForestAttributes;
    private readonly Lazy<HashSet<string>> _tables;
    private readonly Lazy<UnderpassData> _underpasses;
    private readonly Lazy<MapPreviewImage?> _overview;

    public DataPackageInfo Info { get; }

    public SqliteGeodataRepository(string directory)
    {
        string manifestPath = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new PlanningException("Офлайн-пакет не найден. Укажите каталог с manifest.json.");
        }

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement root = json.RootElement;
        _schemaVersion = root.GetProperty("schema_version").GetInt32();
        if (root.TryGetProperty("forest_attributes_version", out JsonElement forestVersion))
        {
            if (!forestVersion.TryGetInt32(out int version) || version != 1)
            {
                throw new PlanningException("Версия forest_attributes_version офлайн-пакета не поддерживается.");
            }
            _hasForestAttributes = true;
        }
        if (_schemaVersion is not (1 or 2 or 3) || root.GetProperty("coordinate_system").GetString() != "EPSG:4326")
        {
            throw new PlanningException("Версия или система координат офлайн-пакета не поддерживается.");
        }

        if (root.TryGetProperty("road_attributes_version", out JsonElement roadVersion))
        {
            if (roadVersion.ValueKind != JsonValueKind.Number || !roadVersion.TryGetInt32(out int version) || version != 1)
            {
                throw new PlanningException("Неподдерживаемая версия road_attributes_version: требуется 1.");
            }
            _hasRoadAttributes = true;
        }

        string db = Path.Combine(directory, "geodata.sqlite");
        if (!File.Exists(db))
        {
            throw new PlanningException("Отсутствует база геоданных.");
        }

        string? expectedHash = root.GetProperty("database_sha256").GetString();
        if (expectedHash is null || !GeodataValidationReceipt.Matches(directory, expectedHash))
        {
            using FileStream stream = new(db, FileMode.Open, FileAccess.Read, FileShare.Read,
                ChecksumBufferBytes, FileOptions.SequentialScan);
#if NET6_0
            using SHA256 algorithm = SHA256.Create();
            string actual = BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", string.Empty, StringComparison.Ordinal);
#else
            string actual = Convert.ToHexString(SHA256.HashData(stream));
#endif
            if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new PlanningException("Контрольная сумма базы не совпадает. Пакет повреждён.");
            }
        }

        double[] b = root.GetProperty("bounds").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        Info = new(
            root.GetProperty("region_id").GetString()!,
            new(b[0], b[1], b[2], b[3]),
            root.GetProperty("attribution").GetString()!,
            false,
            root.GetProperty("status").GetString()!,
            root.TryGetProperty("coverage_boundary", out JsonElement boundary) && boundary.ValueKind != JsonValueKind.Null
                ? ReadCoverage(boundary)
                : root.GetProperty("region_id").GetString() == "belarus" ? BelarusCoverage.Value : null);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = db,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        _tables = new(ReadTableNames);
        if (_hasRoadAttributes)
        {
            ValidateRoadAttributesTable();
        }
        if (_hasForestAttributes && !_tables.Value.Contains("forest_attributes"))
        {
            throw new PlanningException("В пакете отсутствует заявленная таблица forest_attributes.");
        }
        _underpasses = new(ReadUnderpasses);
        _overview = new(ReadOverview);
    }

    private static GeoCoverage ReadCoverage(JsonElement boundary)
    {
        if (boundary.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"coverage_boundary has type {boundary.ValueKind}; an array of coordinates is required.", nameof(boundary));
        }
        List<GeoCoordinate> points = [];
        foreach (JsonElement point in boundary.EnumerateArray())
        {
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
            {
                throw new ArgumentException($"coverage_boundary coordinate has type {point.ValueKind}; an array of exactly longitude and latitude is required.", nameof(boundary));
            }
            points.Add(new GeoCoordinate(point[1].GetDouble(), point[0].GetDouble()));
        }
        return new GeoCoverage(points);
    }

    public Task<IReadOnlyList<MapFeature>> QueryAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        QueryInternalAsync(bounds, null, routing: true, settlementsOnly: false, cancellationToken);

    public Task<IReadOnlyList<MapFeature>> QueryMapAsync(
        GeoBounds bounds,
        double metresPerPixel,
        CancellationToken cancellationToken)
    {
        return QueryInternalAsync(bounds, DetailLevel(metresPerPixel), routing: false, settlementsOnly: false, cancellationToken);
    }

    public Task<IReadOnlyList<MapFeature>> QuerySettlementsAsync(
        GeoBounds bounds, double metresPerPixel, CancellationToken cancellationToken) =>
        QueryInternalAsync(bounds, DetailLevel(metresPerPixel), routing: false, settlementsOnly: true, cancellationToken);

    private int? DetailLevel(double metresPerPixel) =>
        _schemaVersion < 2 || metresPerPixel <= 10 ? null : metresPerPixel > 250 ? 0 : metresPerPixel > 40 ? 1 : 2;

    private sealed record UnderpassData(Dictionary<long, List<long>> Roads, Dictionary<long, UnderpassTopology> Topology,
        UnderpassRoofData Roofs);

    private UnderpassData ReadUnderpasses()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Dictionary<long, List<long>> underpassRoads = [];
        Dictionary<long, UnderpassTopology> topology = [];
        if (_schemaVersion >= 3)
        {
            using SqliteCommand links = connection.CreateCommand();
            links.CommandText = "SELECT candidate_id,road_id FROM underpass_roads ORDER BY candidate_id,road_id";
            using SqliteDataReader linkReader = links.ExecuteReader();
            while (linkReader.Read())
            {
                long candidateId = linkReader.GetInt64(0);
                if (!underpassRoads.TryGetValue(candidateId, out List<long>? roads))
                {
                    roads = [];
                    underpassRoads.Add(candidateId, roads);
                }
                roads.Add(linkReader.GetInt64(1));
            }
        }
        if (_schemaVersion >= 3 && _tables.Value.Contains("underpass_topology"))
        {
            using SqliteCommand nodes = connection.CreateCommand();
            nodes.CommandText = "SELECT candidate_id,network_id,node_ids,entrance_node_ids FROM underpass_topology";
            using SqliteDataReader nodeReader = nodes.ExecuteReader();
            while (nodeReader.Read())
            {
                topology.Add(nodeReader.GetInt64(0), new(nodeReader.GetInt64(1),
                    JsonSerializer.Deserialize<long[]>(nodeReader.GetString(2))!,
                    JsonSerializer.Deserialize<long[]>(nodeReader.GetString(3))!));
            }
        }
        return new(underpassRoads, topology, _schemaVersion >= 3 ? ReadUnderpassRoofs(connection) : new([], []));
    }

    private Task<IReadOnlyList<MapFeature>> QueryInternalAsync(
        GeoBounds bounds, int? lod, bool routing, bool settlementsOnly, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<MapFeature>>(() =>
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        UnderpassData? underpasses = !lod.HasValue && !settlementsOnly ? _underpasses.Value : null;
        using SqliteCommand command = connection.CreateCommand();
        bool indexedLabels = settlementsOnly && _tables.Value.Contains("settlement_index");
        string index = indexedLabels ? "settlement_index" : lod.HasValue ? "display_index" : "feature_index";
        if (!indexedLabels && lod is 0 or 1)
        {
            string coarseIndex = lod == 0 ? "display_index_0" : "display_index_1";
            if (_tables.Value.Contains(coarseIndex))
            {
                index = coarseIndex;
            }
        }
        string table = lod.HasValue ? "display_features" : "features";
        string id = indexedLabels && !lod.HasValue ? "-i.id" : "i.id";
        string approval = lod.HasValue ? "NULL" : "f.approval_id";
        bool bridges = !lod.HasValue && !settlementsOnly && _tables.Value.Contains("bridge_approaches");
        bool roadAttributes = _hasRoadAttributes && !lod.HasValue && !settlementsOnly;
        string bridgeJoin = bridges ? "LEFT JOIN bridge_approaches b ON b.candidate_id=f.id" : string.Empty;
        string roadJoin = roadAttributes ? "LEFT JOIN road_attributes r ON r.feature_id=f.id" : string.Empty;
        bool forests = _hasForestAttributes && !lod.HasValue && !settlementsOnly;
        string forestJoin = forests ? "LEFT JOIN forest_attributes fa ON fa.feature_id=f.id" : string.Empty;
        int forestOrdinal = roadAttributes ? 17 : 6;
        // CROSS JOIN starts with the viewport R-tree bounds even on a freshly prepared country
        // with statistics for the low-cardinality display_lod index.
        command.CommandText = $"""
            SELECT f.id,f.kind,f.wkb,f.name,{approval},{(bridges ? "b.wkb" : "NULL")}
            {(roadAttributes ? ",r.source_id,r.geometry_direction,r.surface,r.surface_value,r.direction,r.lanes_total,r.lanes_forward,r.lanes_backward,r.lanes_centre,r.conflicts,r.source_tags" : string.Empty)},
                {(forests ? "fa.leaf_type,f.source_id" : "NULL,NULL")}
            FROM {index} i CROSS JOIN {table} f ON f.id={id} {bridgeJoin} {roadJoin} {forestJoin}
            WHERE i.minx <= $east AND i.maxx >= $west AND i.miny <= $north AND i.maxy >= $south
            {(lod.HasValue ? "AND f.lod=$lod" : string.Empty)}
            {(settlementsOnly ? "AND f.kind='Settlement' AND trim(f.name)<>''" : string.Empty)}
            ORDER BY {(lod.HasValue ? "CASE WHEN f.kind='GasPipelineCrossingCandidate' THEN 0 ELSE 1 END," : string.Empty)} f.id
            """;
        if (lod.HasValue)
        {
            command.Parameters.AddWithValue("$lod", lod.Value);
        }

        command.Parameters.AddWithValue("$east", bounds.East);
        command.Parameters.AddWithValue("$west", bounds.West);
        command.Parameters.AddWithValue("$north", bounds.North);
        command.Parameters.AddWithValue("$south", bounds.South);
        using SqliteDataReader reader = command.ExecuteReader();
        var result = new List<MapFeature>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enum.TryParse<TerrainKind>(reader.GetString(1), out TerrainKind kind))
            {
                throw new PlanningException("Неизвестный тип геообъекта.");
            }

            long featureId = reader.GetInt64(0);
            MapFeature feature = new(featureId, kind, (byte[])reader[2], reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                underpasses?.Roads.GetValueOrDefault(featureId)?.AsReadOnly(), underpasses?.Topology.GetValueOrDefault(featureId))
            {
                WaterCrossingWkb = reader.IsDBNull(5) ? null : (byte[])reader[5],
                RoadAttributes = roadAttributes && kind is TerrainKind.Road or TerrainKind.BridgeCandidate
                    ? ReadRoadAttributes(reader) : null,
                ForestAttributes = kind == TerrainKind.Forest && !reader.IsDBNull(forestOrdinal)
                    ? new(ReadForestLeafType(reader.GetInt32(forestOrdinal)), reader.GetString(forestOrdinal + 1)) : null
            };
            result.Add(routing && underpasses is not null ? AttachUnderpassRoof(feature, underpasses.Roofs) : feature);
        }

        return result;
    }, cancellationToken);

    private static ForestLeafType ReadForestLeafType(int value) => value switch
    {
        1 => ForestLeafType.Broadleaved,
        2 => ForestLeafType.Needleleaved,
        3 => ForestLeafType.Mixed,
        _ => ForestLeafType.Unknown
    };
}
