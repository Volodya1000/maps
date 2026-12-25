using System.Text;

namespace CableRoutePlanner.UI;

public static class RouteFileName
{
    // Leave space for the extension and duplicate-name suffixes in mobile document providers.
    private const int MaxStemBytes = 180;

    public static string Suggest(string? name)
    {
        string title = name?.Trim() ?? "";
        while (title.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            title = title[..^5].TrimEnd();
        }

        StringBuilder stem = new();
        int bytes = 0;
        bool separator = false;
        foreach (Rune rune in title.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune) && rune.Value != '-')
            {
                separator = stem.Length > 0;
                continue;
            }
            bytes += rune.Utf8SequenceLength + (separator ? 1 : 0);
            if (bytes > MaxStemBytes)
            {
                break;
            }
            if (separator)
            {
                stem.Append('_');
                separator = false;
            }
            stem.Append(rune.ToString());
        }

        string result = stem.ToString();
        if (result.Length == 0)
        {
            return "route";
        }
        return IsDeviceName(result.ToUpperInvariant()) ? "_" + result : result;
    }

    private static bool IsDeviceName(string name) =>
        name is "CON" or "PRN" or "AUX" or "NUL"
        || (name.Length == 4 && name[..3] is "COM" or "LPT" && name[3] is >= '1' and <= '9');
}
