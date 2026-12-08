using System.Text.Json;

namespace CableRoutePlanner.Persistence;

// This is a cache for an immutable, app-private bundled database, not a checksum
// substitute for arbitrary input. Only the installer writes it after SHA-256 and
// SQLite integrity validation. A missing/stale receipt always requires validation.
internal sealed record GeodataValidationReceipt(
    int Version, string DatabaseSha256, long Length, long LastWriteUtcTicks, long CreationUtcTicks)
{
    private const string FileName = ".geodata-validated.json";

    public static GeodataValidationReceipt Capture(string database, string expectedHash)
    {
        FileInfo file = new(database);
        return new(1, expectedHash.ToUpperInvariant(), file.Length,
            file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
    }

    public static bool Matches(string directory, string expectedHash)
    {
        string path = Path.Combine(directory, FileName);
        string database = Path.Combine(directory, "geodata.sqlite");
        if (!File.Exists(path) || !File.Exists(database))
        {
            return false;
        }
        try
        {
            GeodataValidationReceipt? receipt = JsonSerializer.Deserialize<GeodataValidationReceipt>(File.ReadAllText(path));
            return receipt == Capture(database, expectedHash);
        }
        catch (JsonException)
        {
            // An interrupted/old cache is disposable; the database is still verified.
            return false;
        }
    }

    public static void Save(string directory, string expectedHash)
    {
        GeodataValidationReceipt receipt = Capture(Path.Combine(directory, "geodata.sqlite"), expectedHash);
        string temporary = Path.Combine(directory, ".geodata-validation-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(receipt));
            File.Move(temporary, Path.Combine(directory, FileName), overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
