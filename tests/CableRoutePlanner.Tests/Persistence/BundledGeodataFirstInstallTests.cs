using System.Security.Cryptography;
using System.Text.Json;
using CableRoutePlanner.Persistence;
using Xunit;

namespace CableRoutePlanner.Tests;

public sealed partial class BundledGeodataInstallerTests
{
    [Fact]
    public async Task SelfReportedIntegrityCannotAuthorizeUnverifiedSqlite()
    {
        using TemporaryDirectory directory = new();
        byte[] invalid = new byte[8192];
        string manifest = JsonSerializer.Serialize(new
        {
            database_sha256 = Convert.ToHexString(SHA256.HashData(invalid)),
            integrity_check = "ok",
            verified = true
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => InstallBytesAsync(directory.DirectoryPath, invalid, manifest));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "geodata.sqlite")));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "manifest.json")));
        AssertNoTemporaryFiles(directory.DirectoryPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstInstallationCancellationCanBeRetried(bool beforePublication)
    {
        using TemporaryDirectory directory = new();
        using SqliteGeodataFixture source = new();
        using CancellationTokenSource cancellation = new();
        byte[] bytes = ReadDatabase(source);
        string manifest = ReadManifest(source);
        IProgress<string> progress = new InlineProgress(message =>
        {
            if (beforePublication && message == "Публикация карты…")
            {
                cancellation.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BundledGeodataInstaller.InstallAsync(
            directory.DirectoryPath, manifest, ["geodata.sqlite"], _ =>
            {
                if (!beforePublication)
                {
                    cancellation.Cancel();
                }
                return new MemoryStream(bytes);
            }, progress, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "geodata.sqlite")));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "manifest.json")));
        AssertNoTemporaryFiles(directory.DirectoryPath);
        await InstallBytesAsync(directory.DirectoryPath, bytes, manifest);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
    }

    [Fact]
    public async Task CancellationAfterPartialExtractionAllowsCleanRetry()
    {
        using TemporaryDirectory directory = new();
        using SqliteGeodataFixture source = new();
        using CancellationTokenSource cancellation = new();
        byte[] bytes = ReadDatabase(source);
        string manifest = ReadManifest(source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BundledGeodataInstaller.InstallAsync(
            directory.DirectoryPath, manifest, ["geodata.sqlite"],
            _ => new CancellingStream(bytes, cancellation), Progress, cancellation.Token));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "geodata.sqlite")));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "manifest.json")));
        AssertNoTemporaryFiles(directory.DirectoryPath);
        await InstallBytesAsync(directory.DirectoryPath, bytes, manifest);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
    }

    [Fact]
    public async Task UnwritableReceiptDoesNotPreventInstallationOrRepeatLaunch()
    {
        using TemporaryDirectory directory = new();
        using SqliteGeodataFixture source = new();
        byte[] bytes = ReadDatabase(source);
        string manifest = ReadManifest(source);
        Directory.CreateDirectory(Path.Combine(directory.DirectoryPath, ".geodata-validated.json"));
        await InstallBytesAsync(directory.DirectoryPath, bytes, manifest);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
        await BundledGeodataInstaller.InstallAsync(directory.DirectoryPath, manifest, [], File.OpenRead, Progress, default);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
        AssertNoTemporaryFiles(directory.DirectoryPath);
    }

    [Fact]
    public async Task UnreadableReceiptFallsBackToDatabaseValidation()
    {
        using TemporaryDirectory directory = new();
        using SqliteGeodataFixture source = new();
        byte[] bytes = ReadDatabase(source);
        string manifest = ReadManifest(source);
        await InstallBytesAsync(directory.DirectoryPath, bytes, manifest);
        using FileStream exclusive = new(Path.Combine(directory.DirectoryPath, ".geodata-validated.json"),
            FileMode.Open, FileAccess.Read, FileShare.None);
        await BundledGeodataInstaller.InstallAsync(directory.DirectoryPath, manifest, [], File.OpenRead, Progress, default);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
    }

    [Fact]
    public async Task AssetReadFailureLeavesNoPackageAndAllowsRetry()
    {
        using TemporaryDirectory directory = new();
        using SqliteGeodataFixture source = new();
        byte[] bytes = ReadDatabase(source);
        string manifest = ReadManifest(source);
        await Assert.ThrowsAsync<IOException>(() => BundledGeodataInstaller.InstallAsync(
            directory.DirectoryPath, manifest, ["geodata.sqlite"], _ => new FailingReadStream(bytes), Progress, default));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "geodata.sqlite")));
        Assert.False(File.Exists(Path.Combine(directory.DirectoryPath, "manifest.json")));
        AssertNoTemporaryFiles(directory.DirectoryPath);
        await InstallBytesAsync(directory.DirectoryPath, bytes, manifest);
        await AssertPackageAsync(directory.DirectoryPath, bytes, manifest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingCopyPropagatesWriteAndFlushFailures(bool delayed)
    {
        byte[] bytes = [1, 2, 3, 4];
        string checksum = Convert.ToHexString(SHA256.HashData(bytes));
        IOException expected = new("Storage exhausted", unchecked((int)0x80070070));
        using FailingOutputStream output = new(expected, delayed);
        IOException actual = await Assert.ThrowsAsync<IOException>(() => BundledGeodataInstaller.CopyAssetsAsync(
            output, checksum, ["geodata.sqlite"], _ => new MemoryStream(bytes), Progress, default));
        Assert.Same(expected, actual);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4093)]
    [InlineData(1048577)]
    public async Task StreamingHashMatchesIndependentDigestAcrossBuffers(int length)
    {
        byte[] bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        string checksum = Convert.ToHexString(SHA256.HashData(bytes));
        using MemoryStream output = new();
        await BundledGeodataInstaller.CopyAssetsAsync(output, checksum, ["geodata.sqlite"],
            _ => new FragmentedStream(bytes), Progress, default);
        Assert.Equal(bytes, output.ToArray());
    }

    [Fact]
    public async Task StreamingHashRejectsIncorrectDigest()
    {
        using MemoryStream output = new();
        await Assert.ThrowsAsync<InvalidDataException>(() => BundledGeodataInstaller.CopyAssetsAsync(
            output, new string('0', 64), ["geodata.sqlite"], _ => new MemoryStream([1, 2, 3]), Progress, default));
    }

    private sealed class CancellingStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0)
            {
                cancellation.Cancel();
            }
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 4093)], cancellationToken);
        }
    }

    private sealed class FailingOutputStream(IOException error, bool delayed) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            delayed ? base.WriteAsync(buffer, cancellationToken) : ValueTask.FromException(error);

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.FromException(error);
    }

    private sealed class FailingReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("Injected asset I/O failure.");
    }
}
