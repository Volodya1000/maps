using System.IO.Compression;
using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    private const int BlockSide = CanopyBlock.Side;
    private const int BlockCells = BlockSide * BlockSide;
    // CHMv2 native EPSG:3857 tile width at zoom 10, divided by 32,768 pixels.
    private const double NativeResolution = 40075016.68557849 / (1024 * 32768);

    private readonly Dictionary<(int X, int Y), CanopyBlock> _blockCache = [];
    private readonly Queue<(int X, int Y)> _blockOrder = new();

    private List<CanopyBlock> ReadBlocks(SqliteConnection connection, GeoBounds bounds, CancellationToken token)
    {
        using SqliteCommand query = connection.CreateCommand();
        // With two BETWEEN predicates SQLite scans all latitudes of each selected column.
        // Keep x fixed per seek so both parts of PRIMARY KEY(x,y) bound the read.
        query.CommandText = """
            WITH RECURSIVE columns(x) AS (
                SELECT $w UNION ALL SELECT x+1 FROM columns WHERE x < $e
            )
            SELECT b.x,b.y,b.payload FROM columns c CROSS JOIN canopy_blocks b
            WHERE b.x=c.x AND b.y BETWEEN $s AND $n
            """;
        query.Parameters.AddWithValue("$w", GridX(bounds.West) / BlockSide);
        query.Parameters.AddWithValue("$e", GridX(bounds.East) / BlockSide);
        query.Parameters.AddWithValue("$s", GridY(bounds.South) / BlockSide);
        query.Parameters.AddWithValue("$n", GridY(bounds.North) / BlockSide);
        using SqliteDataReader reader = query.ExecuteReader();
        List<CanopyBlock> blocks = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            (int X, int Y) key = (reader.GetInt32(0), reader.GetInt32(1));
            lock (_blockCache)
            {
                if (_blockCache.TryGetValue(key, out CanopyBlock? cached))
                {
                    blocks.Add(cached);
                    continue;
                }
            }
            CanopyBlock decoded = DecodeBlock(key.X, key.Y, (byte[])reader[2]);
            lock (_blockCache)
            {
                if (_blockCache.TryAdd(key, decoded))
                {
                    _blockOrder.Enqueue(key);
                    // Two byte planes per block; at most 16 MiB for the display/routing grids.
                    if (_blockOrder.Count > 512)
                    {
                        _blockCache.Remove(_blockOrder.Dequeue());
                    }
                }
                blocks.Add(_blockCache[key]);
            }
        }
        return blocks;
    }

    private static CanopyBlock DecodeBlock(int x, int y, byte[] payload)
    {
        byte[] planes = ReadPlanes(payload);
        byte[] classes = new byte[BlockCells];
        byte[] display = new byte[BlockCells];
        for (int row = 0; row < BlockSide; row++)
        {
            int required = MinimumValid(y * BlockSide + row);
            int crowns = 0, valid = 0;
            for (int col = 0; col < BlockSide; col++)
            {
                int i = row * BlockSide + col;
                DecodeCell(planes, i, ref crowns, ref valid);
                if (valid >= required)
                {
                    classes[i] = crowns * 10 >= valid * 7 ? (byte)2 : (byte)1;
                    // Classify the exact ratio before the inspector rounds it. Include 100% in the last band.
                    int band = 1 + crowns * CanopyBlock.DisplayBandCount / valid;
                    display[i] = (byte)Math.Min(band, CanopyBlock.DisplayBandCount);
                }
            }
        }
        return new(x, y, classes) { DisplayClasses = display };
    }

    private static CanopySample? ReadBlockSample(SqliteConnection connection, GeoCoordinate coordinate)
    {
        int x = GridX(coordinate.Longitude), y = GridY(coordinate.Latitude);
        using SqliteCommand query = connection.CreateCommand();
        query.CommandText = "SELECT payload FROM canopy_blocks WHERE x=$x AND y=$y";
        query.Parameters.AddWithValue("$x", x / BlockSide);
        query.Parameters.AddWithValue("$y", y / BlockSide);
        if (query.ExecuteScalar() is not byte[] payload)
        {
            return null;
        }
        byte[] planes = ReadPlanes(payload);
        int start = y % BlockSide * BlockSide;
        int crowns = 0, valid = 0;
        for (int i = start; i <= start + x % BlockSide; i++)
        {
            DecodeCell(planes, i, ref crowns, ref valid);
        }
        return valid >= MinimumValid(y) ? new(100d * crowns / valid) : null;
    }

    private static int GridX(double longitude) => (int)Math.Floor(longitude * CanopyBlock.ColumnsPerDegree);
    private static int GridY(double latitude) => (int)Math.Floor(latitude * CanopyBlock.RowsPerDegree);

    private static int MinimumValid(int y)
    {
        double latitude = (y + 0.5) / CanopyBlock.RowsPerDegree * Math.PI / 180;
        int side = (int)Math.Round(20 / (NativeResolution * Math.Cos(latitude)));
        return (side * side * 4 + 4) / 5;
    }

    private static void DecodeCell(byte[] planes, int i, ref int crowns, ref int valid)
    {
        crowns = (crowns + planes[i] + (planes[2 * BlockCells + i] << 8)) & 65535;
        valid = (valid + planes[BlockCells + i] + (planes[3 * BlockCells + i] << 8)) & 65535;
        if (crowns > valid)
        {
            throw new InvalidDataException("Число пикселей крон превышает число измеренных пикселей.");
        }
    }

    private static byte[] ReadPlanes(byte[] payload)
    {
        using MemoryStream input = new(payload, writable: false);
        using ZLibStream stream = new(input, CompressionMode.Decompress);
        byte[] planes = new byte[4 * BlockCells];
        int offset = 0;
        while (offset < planes.Length)
        {
            int count = stream.Read(planes, offset, planes.Length - offset);
            if (count == 0)
            {
                throw new InvalidDataException("Неполный блок измерений крон.");
            }
            offset += count;
        }
        if (stream.ReadByte() != -1)
        {
            throw new InvalidDataException("Некорректный размер блока измерений крон.");
        }
        return planes;
    }
}
