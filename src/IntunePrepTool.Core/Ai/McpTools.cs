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

    private static readonly string[] LibraryTools = ["ipt_library_list", "ipt_library_status"], LibraryAddTools = ["ipt_library_add", "ipt_library_import", "ipt_library_import_folder"];

    public static IReadOnlyList<string> For(AiAccess access, AiLibrary? library = null) =>
    [
        .. ReadTools, .. access >= AiAccess.Build ? BuildTools : [], .. access == AiAccess.Upload ? UploadTools : [],
        .. library is null ? [] : LibraryTools, .. library is { Add: true } && access >= AiAccess.Build ? LibraryAddTools : []
    ];

    public static IReadOnlyList<string> Options(AiAccess access, AiLibrary? library = null) =>
    [
        .. access switch { AiAccess.Upload => [AllowUpload], AiAccess.Build => [AllowChanges], _ => Array.Empty<string>() }, .. library?.Options ?? []
    ];

    /// <summary>The options after the package folder. False: something is not right, so nothing is allowed.</summary>
    public static bool TryParse(IReadOnlyList<string> options, out AiAccess access, out AiLibrary? library)
    {
        library = null;
        access = options is [AllowUpload, ..] ? AiAccess.Upload : options is [AllowChanges, ..] ? AiAccess.Build : AiAccess.Read;
        IReadOnlyList<string> rest = access == AiAccess.Read ? options : [.. options.Skip(1)];
        return rest.Count == 0 || AiLibrary.TryParse(rest, out library);
    }

    public static AiAccess Access(IEnumerable<string> arguments) =>
        arguments.Contains(AllowUpload) ? AiAccess.Upload : arguments.Contains(AllowChanges) ? AiAccess.Build : AiAccess.Read;
}
