using System.Text.Json;
using CableRoutePlanner.Application;

namespace CableRoutePlanner.Persistence;

public sealed class JsonForestDisplaySettings(string path) : IForestDisplaySettings
{
    public bool ShowForestInformation
    {
        get => !File.Exists(path) || JsonSerializer.Deserialize<bool>(File.ReadAllText(path));
        set
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
    }
}
