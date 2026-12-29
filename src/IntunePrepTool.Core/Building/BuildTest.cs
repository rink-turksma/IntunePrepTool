using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Building;

/// <summary>The result of the last Windows Sandbox test, next to the build. It only counts for exactly that build.</summary>
public sealed record BuildTest(bool Passed, DateTime TestedUtc)
{
    private const string FileName = "test-result.json";

    /// <summary>The folder of one built app, with source and output below it.</summary>
    public static string FolderOf(string intuneWin) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(intuneWin)!, ".."));

    // Supersede any previous pass before starting the guest. The exclusive handle also
    // prevents another MCP process from testing the same build at the same time.
    public static FileStream Begin(string intuneWin)
    {
        var result = Path.Combine(FolderOf(intuneWin), FileName);
        var lease = new FileStream(result + ".lock", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            // An interrupted test must leave no result, just the local diagnostic log.
            File.Delete(result);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public static async Task SaveAsync(string intuneWin, string? fingerprint, bool passed, DateTime testedUtc, JsonNode steps, bool restart) =>
        await File.WriteAllTextAsync(Path.Combine(FolderOf(intuneWin), FileName), new JsonObject
        {
            ["schema"] = 1, ["build"] = fingerprint, ["passed"] = passed, ["testedUtc"] = testedUtc, ["steps"] = steps, ["restart"] = restart
        }.ToJsonString(PackageProjectSerializer.Options)).ConfigureAwait(false);

    /// <summary>Null when this build was not tested.</summary>
    public static BuildTest? Find(string? intuneWin, string? fingerprint)
    {
        if (string.IsNullOrEmpty(intuneWin) || string.IsNullOrEmpty(fingerprint)) return null;
        try
        {
            var data = JsonNode.Parse(File.ReadAllText(Path.Combine(FolderOf(intuneWin), FileName)));
            return data?["build"]?.GetValue<string>() == fingerprint
                ? new BuildTest(data["passed"]!.GetValue<bool>(), data["testedUtc"]!.GetValue<DateTime>().ToUniversalTime()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or NullReferenceException) { return null; }
    }
}
