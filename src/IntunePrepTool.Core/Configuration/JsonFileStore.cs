using System.Text.Json;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Configuration;

/// <summary>Small helper to load/save a settings object as JSON. Missing or broken files give defaults.</summary>
public static class JsonFileStore
{
    public static T Load<T>(string path) where T : new()
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), PackageProjectSerializer.Options) ?? new T()
                : new T();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new T();
        }
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, PackageProjectSerializer.Options));
        File.Move(temp, path, overwrite: true);
    }
}
