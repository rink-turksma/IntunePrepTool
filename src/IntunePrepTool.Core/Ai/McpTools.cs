namespace IntunePrepTool.Core.Ai;

/// <summary>The tools of the local MCP server, per permission that the user gives a client.</summary>
public static class McpTools
{
    /// <summary>Starts IntunePrepTool.exe as the MCP server.</summary>
    public const string ServerOption = "--mcp";

    public const string AllowChanges = "--allow-changes";

    public static IReadOnlyList<string> Read { get; } = ["ipt_info", "ipt_inspect", "ipt_validate"];

    /// <summary>Write new files in the package folder or start Windows Sandbox. Only with "Create, build and test".</summary>
    public static IReadOnlyList<string> Changes { get; } = ["ipt_create_msi", "ipt_update", "ipt_build", "ipt_test", "ipt_status"];

    public static IReadOnlyList<string> For(bool changes) => changes ? [.. Read, .. Changes] : Read;
}
