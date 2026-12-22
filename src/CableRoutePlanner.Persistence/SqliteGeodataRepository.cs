using System.Collections.ObjectModel;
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

    private readonly ICanopyForestGeometry? _canopyGeometry;
    private readonly bool _packedCanopy;
    private readonly bool _canopyPreviews;

    public SqliteGeodataRepository(string directory, ICanopyForestGeometry? canopyGeometry = null)
    {
        _canopyGeometry = canopyGeometry;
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
                : root.GetProperty("region_id").GetString() == "belarus" ? BelarusCoverage.Value : null)
        {
            DatabaseIdentity = expectedHash
        };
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
        if (root.TryGetProperty("canopy_grid_version", out JsonElement canopyVersion))
        {
            if (!canopyVersion.TryGetInt32(out int version) || version is not (1 or 2 or 3)
                || !_tables.Value.Contains(version == 3 ? "canopy_blocks" : "canopy_samples"))
            {
                throw new PlanningException("Некорректное описание слоя крон CHMv2.");
            }
            _packedCanopy = version == 3;
            _canopyPreviews = _packedCanopy && root.TryGetProperty("canopy_previews", out JsonElement previews) && previews.GetBoolean();
            Info = Info with { HasCanopySamples = true, Examples = ReadExamples(root) };
        }
        _underpasses = new(ReadUnderpasses);
        _overview = new(ReadOverview);
    }

    private ReadOnlyCollection<RouteExample> ReadExamples(JsonElement root)
    {
        List<RouteExample> result = [];
        if (!root.TryGetProperty("route_examples", out JsonElement routes))
        {
            return result.AsReadOnly();
        }
        foreach (JsonElement route in routes.EnumerateArray())
        {
            string? name = route.GetProperty("name").GetString();
            GeoCoordinate start = ReadPoint(route.GetProperty("start"));
            GeoCoordinate end = ReadPoint(route.GetProperty("end"));
            if (string.IsNullOrWhiteSpace(name) || !Info.Contains(start) || !Info.Contains(end) || start == end)
            {
                throw new PlanningException($"Недопустимый пример маршрута «{name}» ({start} — {end}).");
            }
            result.Add(new(name, start, end));
        }
        return result.AsReadOnly();

        static GeoCoordinate ReadPoint(JsonElement point) => new(point[1].GetDouble(), point[0].GetDouble());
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

    public Task<IReadOnlyList<MapFeature>> QueryLandCoverAsync(GeoBounds bounds, CancellationToken cancellationToken) =>
        QueryInternalAsync(bounds, null, routing: false, settlementsOnly: false, cancellationToken, classifyCanopy: false);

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
        _schemaVersion < 2 || metresPerPixel <= 10 ? null : metresPerPixel > 250 ? 0 : metresPerPixel > CanopyBlock.DisplayMaxResolution ? 1 : 2;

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
        GeoBounds bounds, int? lod, bool routing, bool settlementsOnly, CancellationToken cancellationToken, bool classifyCanopy = true) =>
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
        bool displayCanopy = !routing && !settlementsOnly && !lod.HasValue && _tables.Value.Contains("forest_display");
        const string WithinBounds = "i.minx <= $east AND i.maxx >= $west AND i.miny <= $north AND i.maxy >= $south";
        string emptyRoadColumns = roadAttributes ? "NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL,NULL," : string.Empty;
        string displayForests = displayCanopy ? $"""
            UNION ALL SELECT -d.id,d.kind,d.wkb,d.name,NULL,NULL,{emptyRoadColumns}d.leaf_type,d.source_id,d.outline_wkb
            FROM forest_display_index i CROSS JOIN forest_display d ON d.id=i.id WHERE {WithinBounds}
            """ : string.Empty;
        int forestOrdinal = roadAttributes ? 17 : 6;
        // CROSS JOIN starts with the viewport R-tree bounds even on a freshly prepared country
        // with statistics for the low-cardinality display_lod index.
        command.CommandText = $"""
            SELECT f.id,f.kind,f.wkb,f.name,{approval},{(bridges ? "b.wkb" : "NULL")}
            {(roadAttributes ? ",r.source_id,r.geometry_direction,r.surface,r.surface_value,r.direction,r.lanes_total,r.lanes_forward,r.lanes_backward,r.lanes_centre,r.conflicts,r.source_tags" : string.Empty)},
                {(forests ? "fa.leaf_type,f.source_id" : "NULL,NULL")},NULL
            FROM {index} i CROSS JOIN {table} f ON f.id={id} {bridgeJoin} {roadJoin} {forestJoin}
            WHERE {WithinBounds}
            {(displayCanopy ? "AND f.kind NOT IN ('Forest','DenseForest','OpenCanopyForest')" : string.Empty)}
            {(lod.HasValue ? "AND f.lod=$lod" : string.Empty)}
            {(settlementsOnly ? "AND f.kind='Settlement' AND trim(f.name)<>''" : string.Empty)}
            {displayForests}
            ORDER BY {(lod.HasValue ? "CASE WHEN f.kind='GasPipelineCrossingCandidate' THEN 0 ELSE 1 END," : string.Empty)} 1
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
                ForestOutlineWkb = reader.IsDBNull(forestOrdinal + 2) ? null : (byte[])reader[forestOrdinal + 2],
                WaterCrossingWkb = reader.IsDBNull(5) ? null : (byte[])reader[5],
                RoadAttributes = roadAttributes && kind is TerrainKind.Road or TerrainKind.BridgeCandidate
                    ? ReadRoadAttributes(reader) : null,
                ForestAttributes = kind is (TerrainKind.Forest or TerrainKind.DenseForest or TerrainKind.OpenCanopyForest) && !reader.IsDBNull(forestOrdinal)
                    ? new(ReadForestLeafType(reader.GetInt32(forestOrdinal)), reader.GetString(forestOrdinal + 1)) : null
            };
            result.Add(routing && underpasses is not null ? AttachUnderpassRoof(feature, underpasses.Roofs) : feature);
        }

        if (classifyCanopy && _packedCanopy && (!lod.HasValue || (!routing && lod == 2))
            && !settlementsOnly && result.Any(feature => feature.Kind == TerrainKind.Forest))
        {
            reader.Close();
            List<CanopyBlock> blocks = ReadBlocks(connection, bounds, cancellationToken);
            if (!routing)
            {
                // Display samples the grid directly; only routing builds exact vector obstacles.
                return result.Select(feature => feature.Kind == TerrainKind.Forest
                    ? feature with { CanopyBlocks = blocks } : feature).ToArray();
            }
            ICanopyForestGeometry geometry = _canopyGeometry ?? throw new PlanningException("Обработчик лесного слоя не подключён.");
            return geometry.Apply(result, blocks, bounds, routing, cancellationToken);
        }
        return result;
    }, cancellationToken);

    public Task<CanopySample?> ReadCanopyAsync(GeoCoordinate coordinate, CancellationToken cancellationToken)
    {
        if (!Info.HasCanopySamples || !Info.Contains(coordinate))
        {
            return Task.FromResult<CanopySample?>(null);
        }
        return Task.Run<CanopySample?>(() =>
        {
            using SqliteConnection connection = new(_connectionString);
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            if (_packedCanopy)
            {
                return ReadBlockSample(connection, coordinate);
            }
            // Both grid formats store 1/10000 degree longitude by 1/20000 degree latitude cells.
            command.CommandText = "SELECT valid,crowns FROM canopy_samples WHERE x=$x AND y=$y";
            command.Parameters.AddWithValue("$x", (int)Math.Floor(coordinate.Longitude * 10000));
            command.Parameters.AddWithValue("$y", (int)Math.Floor(coordinate.Latitude * 20000));
            using SqliteDataReader reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }
            int valid = reader.GetInt32(0);
            int crowns = reader.GetInt32(1);
            if (valid <= 0 || crowns < 0 || crowns > valid)
            {
                throw new InvalidDataException($"canopy_samples: valid={valid}, crowns={crowns}");
            }
            return new CanopySample(100d * crowns / valid);
        }, cancellationToken);
    }

    private static ForestLeafType ReadForestLeafType(int value) => value switch
    {
        1 => ForestLeafType.Broadleaved,
        2 => ForestLeafType.Needleleaved,
        3 => ForestLeafType.Mixed,
        _ => ForestLeafType.Unknown
    };
}
