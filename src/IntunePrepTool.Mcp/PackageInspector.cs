using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;
using Microsoft.Win32.SafeHandles;

namespace IntunePrepTool.Mcp;

internal sealed class PackageInspector
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly string _root;

    private PackageInspector(string root) => _root = root;

    public string Root => _root;

    /// <summary>A package that was read, with a digest to notice later changes. Error is set when it could not be read.</summary>
    public sealed record Loaded(PackageProject? Project, bool HasVersion, string Digest, JsonElement? Error);

    public static PackageInspector? Create(string directory) =>
        PackageFolder.Resolve(directory) is { } root ? new PackageInspector(root) : null;

    private FileStream? Open(string relative)
    {
        if (PackageFolder.Find(_root, relative, PackageProject.FileExtension) is not { } file) return null;
        var stream = file.OpenRead();
        // Recheck the opened handle before reading in case a parent was replaced by a junction.
        if (OperatingSystem.IsWindows() && !MatchesHandle(stream.SafeFileHandle, file.FullName))
        {
            stream.Dispose();
            return null;
        }
        return stream;
    }

    private static bool MatchesHandle(SafeFileHandle handle, string path)
    {
        var buffer = new char[path.Length + 5];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        return length == path.Length + 4 &&
               buffer.AsSpan(0, (int)length).Equals((@"\\?\" + path).AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint size, uint flags);

    public JsonElement Inspect(string relative, out bool failed)
    {
        var loaded = Load(relative);
        failed = loaded.Project is null;
        // A missing version would otherwise look like Core's default for a new project.
        return loaded.Project is { } project ? PackageSummary.Create(project, loaded.HasVersion ? project.Version : null) : loaded.Error!.Value;
    }

    public Loaded Load(string relative)
    {
        byte[] bytes;
        string path;
        try
        {
            using var file = Open(relative);
            if (file is null) return Error("Use an existing relative .iptpkg path inside the package folder.");
            var length = file.Length;
            path = file.Name;
            if (length > MaxBytes) return Error("Package exceeds 8 MiB.");
            bytes = new byte[(int)length];
            file.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Error("Cannot read package. Check path and permissions.");
        }

        try
        {
            ReadOnlySpan<byte> content = bytes;
            if (content.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
            var json = new UTF8Encoding(false, true).GetString(content);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String || !data.TryGetProperty("components", out var components) ||
                components.ValueKind != JsonValueKind.Array)
                return Error("Expected an IntunePrepTool package.");
            // Bound normalization work before Core migrates legacy apps and dependencies.
            if (components.GetArrayLength() > 1024 || (data.TryGetProperty("apps", out var apps) && apps.GetArrayLength() > 64))
                return Error("Inspection supports up to 64 apps and 1024 actions.");
            var project = PackageProjectSerializer.Deserialize(json);
            project.MarkSaved(path);
            _ = PackageSummary.Create(project, null); // parts that cannot be summarized make the package unusable for every tool
            return new(project, data.TryGetProperty("version", out _), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), null);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            // Core and JSON errors can contain arbitrary package data, including script text.
            return Error("Invalid or unsupported package. Check it in IntunePrepTool.");
        }
    }

    private static Loaded Error(string error) => new(null, false, "", JsonSerializer.SerializeToElement(new { error }));
}
