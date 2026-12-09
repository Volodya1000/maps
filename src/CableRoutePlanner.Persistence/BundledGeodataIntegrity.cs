using System.Text.Json;

namespace CableRoutePlanner.Persistence;

// A reviewed build input, never a flag or receipt supplied by the package being
// installed. Unknown digests fall back to full SQLite validation on the device.
internal static class BundledGeodataIntegrity
{
    private static readonly Lazy<string?> VerifiedSha256 = new(() =>
    {
        using Stream stream = typeof(BundledGeodataIntegrity).Assembly
            .GetManifestResourceStream("CableRoutePlanner.Persistence.BundledGeodataIntegrity.json")
            ?? throw new InvalidOperationException("Bundled geodata integrity identity is missing.");
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        return root.GetProperty("integrity_check").GetString() == "ok"
            ? root.GetProperty("database_sha256").GetString() : null;
    });

    public static bool IsVerified(string databaseSha256) =>
        string.Equals(VerifiedSha256.Value, databaseSha256, StringComparison.OrdinalIgnoreCase);
}
