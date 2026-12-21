using CableRoutePlanner.Application;
using CableRoutePlanner.Persistence;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed class SatellitePackageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("tms")]
    [InlineData("xyz")]
    public void ReadsOnlyTheRequestedXyzTileFromTheConfiguredDirectory(string? scheme)
    {
        using TemporaryDirectory main = new();
        using TemporaryDirectory external = new();
        byte[] expected = SatelliteFixture.Image(SKEncodedImageFormat.Jpeg);
        SatelliteFixture.Create(external.DirectoryPath, scheme, "jpg", image: expected);
        using ServiceProvider services = new ServiceCollection()
            .AddPersistence(main.DirectoryPath, Path.Combine(main.DirectoryPath, "settings.json"),
                satelliteDirectory: external.DirectoryPath)
            .BuildServiceProvider();
        ISatelliteTiles tiles = services.GetRequiredService<ISatelliteTiles>();

        Assert.Equal(new SatelliteTileSet(13, 13, "© Synthetic"), tiles.Info);
        Assert.Equal(expected, tiles.ReadTile(13, 4710, 2630));
        Assert.Null(tiles.ReadTile(13, 4710, 5561));
        Assert.Null(tiles.ReadTile(13, 4711, 2630));
        Assert.Null(tiles.ReadTile(12, 4710, 2630));
        Assert.Null(tiles.ReadTile(14, 4710, 2630));
        Assert.Null(tiles.ReadTile(13, -1, 2630));
        Assert.Null(tiles.ReadTile(13, 8192, 2630));
        Assert.Null(tiles.ReadTile(13, 4710, -1));
        Assert.Null(tiles.ReadTile(13, 4710, 8192));
    }

    [Theory]
    [InlineData("tms", "pbf", "source", 13)]
    [InlineData("other", "png", "source", 13)]
    [InlineData("tms", "png", " ", 13)]
    [InlineData("xyz", "png", "<a>source</a>", 13)]
    [InlineData("xyz", "png", "source", -1)]
    [InlineData("xyz", "png", "source", 20)]
    public void UnsupportedPackagesDoNotOfferAnImageryLayer(string scheme, string format, string attribution, int zoom)
    {
        using TemporaryDirectory directory = new();
        SatelliteFixture.Create(directory.DirectoryPath, scheme, format, attribution, zoom: zoom);

        MbTilesSatellite tiles = new(directory.DirectoryPath);

        Assert.Null(tiles.Info);
        Assert.Null(tiles.ReadTile(13, 4710, 2630));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1048576, true)]
    [InlineData(1048577, false)]
    public void ReadsOnlyNonemptyBlobsWithinTheTileBudget(int size, bool accepted)
    {
        using TemporaryDirectory directory = new();
        SatelliteFixture.Create(directory.DirectoryPath, image: new byte[size]);

        byte[]? tile = new MbTilesSatellite(directory.DirectoryPath).ReadTile(13, 4710, 2630);

        Assert.Equal(accepted ? size : null, tile?.Length);
    }

    [Fact]
    public void LosingAnOpenPackageDoesNotRecreateOrReplaceIt()
    {
        using TemporaryDirectory directory = new();
        SatelliteFixture.Create(directory.DirectoryPath);
        MbTilesSatellite tiles = new(directory.DirectoryPath);
        Assert.NotNull(tiles.ReadTile(13, 4710, 2630));

        File.Delete(Path.Combine(directory.DirectoryPath, "satellite.mbtiles"));

        Assert.Null(tiles.ReadTile(13, 4710, 2630));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory.DirectoryPath));
    }
}
