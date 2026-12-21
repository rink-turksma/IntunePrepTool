using System.Text.Json;
using System.Text.Json.Serialization;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Persistence;

/// <summary>Reads and writes .iptpkg package project files (indented JSON).</summary>
public static class PackageProjectSerializer
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowOutOfOrderMetadataProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize(PackageProject project) => JsonSerializer.Serialize(project, Options);

    public static PackageProject Deserialize(string json)
    {
        var project = JsonSerializer.Deserialize<PackageProject>(json, Options)
                      ?? throw new InvalidDataException("The package file is empty.");

        if (project.SchemaVersion > PackageProject.CurrentSchemaVersion)
            throw new InvalidDataException(
                $"This package was saved with a newer version of IntunePrepTool (schema {project.SchemaVersion}).");

        project.NormalizeApps(); // migrates schema 1 (System/User fields) to one entry per Win32 app
        project.UpdateActionNumbers();
        return project;
    }

    public static void Save(PackageProject project, string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        project.ModifiedUtc = DateTime.UtcNow;

        // Write to a temp file first so a crash never leaves a half-written package file.
        var temp = path + ".tmp";
        File.WriteAllText(temp, Serialize(project));
        File.Move(temp, path, overwrite: true);

        project.MarkSaved(path);
    }

    public static PackageProject Load(string path)
    {
        var project = Deserialize(File.ReadAllText(path));
        project.MarkSaved(path);
        return project;
    }
}
