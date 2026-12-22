using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CableRoutePlanner.Persistence;
using Microsoft.Data.Sqlite;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using CableRoutePlanner.Infrastructure.Forests;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class NationalCanopyTests
{
    [Fact]
    public async Task PackedRepositoryReadsExactCountsAndUsesTheInclusiveRouteThreshold()
    {
        int x = 270010, y = 1080010;
        GeoCoordinate At(int column) => new((y + 0.5) / 20000, (column + 0.5) / 10000);
        Geometry woodland = GeometryFactory.Default.ToGeometry(new Envelope(27, 27.006, 54, 54.006));
        using SqliteGeodataFixture fixture = new([new MapFeature(44, TerrainKind.Forest, woodland.AsBinary(), "")], displayLod: 2);
        (int Crowns, int Valid, byte Band)[] measurements =
        [
            (524, 750, 7), (525, 750, 8), (0, 750, 1), (0, 0, 0), (500, 500, 0),
            (79, 800, 1), (80, 800, 2), (159, 800, 2), (160, 800, 3),
            (199, 800, 3), (200, 800, 3), (239, 800, 3), (240, 800, 4),
            (319, 800, 4), (320, 800, 5), (399, 800, 5), (400, 800, 6),
            (479, 800, 6), (480, 800, 7), (559, 800, 7), (560, 800, 8),
            (639, 800, 8), (640, 800, 9), (719, 800, 9), (720, 800, 10),
            (799, 800, 10), (800, 800, 10), (0, 0, 0)
        ];
        string database = Path.Combine(fixture.DirectoryPath, "geodata.sqlite");
        using (SqliteConnection connection = new(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using SqliteCommand sql = connection.CreateCommand();
            sql.CommandText = "CREATE TABLE canopy_blocks(x INTEGER,y INTEGER,payload BLOB,PRIMARY KEY(x,y)) WITHOUT ROWID;"
                + "INSERT INTO canopy_blocks VALUES($x,$y,$blob)";
            sql.Parameters.AddWithValue("$x", x / 128);
            sql.Parameters.AddWithValue("$y", y / 128);
            byte[] planes = new byte[4 * 128 * 128];
            int first = (y % 128) * 128 + x % 128;
            SetDelta(first, measurements[0].Crowns, measurements[0].Valid);
            for (int i = 1; i < measurements.Length; i++)
            {
                SetDelta(first + i, measurements[i].Crowns - measurements[i - 1].Crowns,
                    measurements[i].Valid - measurements[i - 1].Valid);
            }
            using MemoryStream buffer = new();
            using (ZLibStream compression = new(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                compression.Write(planes);
            }
            sql.Parameters.AddWithValue("$blob", buffer.ToArray());
            sql.ExecuteNonQuery();

            void SetDelta(int i, int crowns, int valid)
            {
                planes[i] = (byte)crowns;
                planes[16384 + i] = (byte)valid;
                planes[32768 + i] = (byte)(crowns >> 8);
                planes[49152 + i] = (byte)(valid >> 8);
            }
        }
        string manifest = Path.Combine(fixture.DirectoryPath, "manifest.json");
        JsonNode metadata = JsonNode.Parse(File.ReadAllText(manifest))!;
        metadata["canopy_grid_version"] = 3;
        metadata["database_sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(database)));
        File.WriteAllText(manifest, metadata.ToJsonString());
        SqliteGeodataRepository repository = new(fixture.DirectoryPath, new CanopyForestGeometry());
        Assert.Equal(100d * 524 / 750, (await repository.ReadCanopyAsync(At(x), default))!.CoverPercent);
        Assert.Equal(70, (await repository.ReadCanopyAsync(At(x + 1), default))!.CoverPercent);
        Assert.Equal(0, (await repository.ReadCanopyAsync(At(x + 2), default))!.CoverPercent);
        Assert.Null(await repository.ReadCanopyAsync(At(x + 3), default));
        int sample = y % 128 * 128 + x % 128;
        foreach (double resolution in new[] { 1d, 20d })
        {
            IReadOnlyList<MapFeature> display = await repository.QueryMapAsync(repository.Info.Bounds, resolution, default);
            CanopyBlock displayed = Assert.Single(Assert.Single(display).CanopyBlocks);
            byte[] bands = Assert.IsType<byte[]>(displayed.DisplayClasses);
            Assert.Equal(measurements.Select(m => m.Band), bands.AsSpan(sample, measurements.Length).ToArray());
        }
        IReadOnlyList<MapFeature> route = await repository.QueryAsync(repository.Info.Bounds, default);
        Geometry dense = new WKBReader().Read(Assert.Single(route, f => f.Kind == TerrainKind.DenseForest).Wkb);
        Assert.False(dense.Covers(new Point(At(x).Longitude, At(x).Latitude)));
        Assert.True(dense.Covers(new Point(At(x + 1).Longitude, At(x + 1).Latitude)));
        Assert.Equal(TerrainKind.Forest, Assert.Single(await repository.QueryLandCoverAsync(repository.Info.Bounds, default)).Kind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NationalBlockClassesRespectForestHolesUnknownCellsAndTileSeams(bool routing)
    {
        // The OSM forest spans the boundary between adjacent 128-cell blocks.
        WKTReader text = new();
        Geometry forest = text.Read("POLYGON ((0.0124 0.0001,0.0133 0.0001,0.0133 0.0005,0.0124 0.0005,0.0124 0.0001),"
            + "(0.01272 0.00022,0.01272 0.00028,0.01278 0.00028,0.01278 0.00022,0.01272 0.00022))");
        MapFeature original = new(91, TerrainKind.Forest, forest.AsBinary(), "Лес");
        CanopyBlock left = new(0, 0, new byte[128 * 128]);
        CanopyBlock right = new(1, 0, new byte[128 * 128]);
        for (int y = 0; y < 12; y++)
        {
            Array.Fill(left.Classes, (byte)2, y * 128 + 125, 3);
            Array.Fill(right.Classes, (byte)2, y * 128, 2);
            Array.Fill(right.Classes, (byte)1, y * 128 + 2, 4);
        }

        CanopyForestGeometry processor = new();
        IReadOnlyList<MapFeature> result = processor.Apply([original], [left, right], new(0, 0, 0.02, 0.001), routing, default);
        WKBReader reader = new();
        Geometry dense = reader.Read(Assert.Single(result, f => f.Kind == TerrainKind.DenseForest).Wkb);
        Geometry open = reader.Read(Assert.Single(result, f => f.Kind == TerrainKind.OpenCanopyForest).Wkb);
        Geometry baseForest = reader.Read(Assert.Single(result, f => f.Kind == TerrainKind.Forest).Wkb);
        Assert.True(dense.Covers(new Point(0.0128, 0.00035)));
        Assert.False(dense.Covers(new Point(0.01275, 0.00025)));
        Assert.True(open.Covers(new Point(0.01315, 0.00035)));
        Assert.True(baseForest.Covers(new Point(0.01245, 0.00035)));
        Assert.False(dense.Covers(new Point(0.0128, 0.00055)));
        if (routing)
        {
            Assert.False(open.Covers(new Point(0.0128, 0.00035)));
            Assert.Equal(forest.Area, dense.Area + open.Area + baseForest.Area, 12);
        }
        else
        {
            byte[] outline = Assert.IsType<byte[]>(Assert.Single(result, f => f.Kind == TerrainKind.Forest).ForestOutlineWkb);
            Assert.True(reader.Read(outline).EqualsTopologically(forest.Boundary));
        }
    }
}
