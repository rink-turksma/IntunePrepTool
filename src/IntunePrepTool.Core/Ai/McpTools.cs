namespace IntunePrepTool.Core.Ai;

/// <summary>What the user allows a client. Each level includes the ones before it.</summary>
public enum AiAccess
{
    Read,

    /// <summary>Create, update, build and test packages in the package folder.</summary>
    Build,

    /// <summary>Also ask for an upload. The user always approves it in a window of IntunePrepTool.</summary>
    Upload
}

/// <summary>The tools of the local MCP server, per permission that the user gives a client.</summary>
public static class McpTools
{
    /// <summary>Starts IntunePrepTool.exe as the MCP server.</summary>
    public const string ServerOption = "--mcp";

    public const string AllowChanges = "--allow-changes";
    public const string AllowUpload = "--allow-upload-requests";

    private static readonly string[] ReadTools = ["ipt_info", "ipt_inspect", "ipt_validate"];
    private static readonly string[] BuildTools = ["ipt_create", "ipt_update", "ipt_exe_uninstall", "ipt_build", "ipt_test", "ipt_capture", "ipt_document", "ipt_status"];
    private static readonly string[] UploadTools = ["ipt_plan_upload", "ipt_publish", "ipt_change_assignments"];

    public static IReadOnlyList<string> For(AiAccess access) => access switch
    {
        AiAccess.Upload => [.. ReadTools, .. BuildTools, .. UploadTools],
        AiAccess.Build => [.. ReadTools, .. BuildTools],
        _ => ReadTools
    };

    public static IReadOnlyList<string> Options(AiAccess access) => access switch
    {
        AiAccess.Upload => [AllowUpload],
        AiAccess.Build => [AllowChanges],
        _ => []
    };

    public static AiAccess Access(IEnumerable<string> arguments) =>
        arguments.Contains(AllowUpload) ? AiAccess.Upload : arguments.Contains(AllowChanges) ? AiAccess.Build : AiAccess.Read;
}
