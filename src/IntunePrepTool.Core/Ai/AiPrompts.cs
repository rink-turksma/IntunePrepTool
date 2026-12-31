namespace IntunePrepTool.Core.Ai;

/// <summary>A short example for one tool. {0} is the package; the user fills in what is between [brackets].</summary>
public sealed record AiPrompt(string Tool, string Title, string Text)
{
    public const string AnyPackage = "[package]";

    public bool NeedsPackage => Text.Contains("{0}", StringComparison.Ordinal);

    public string For(string? package) => Text.Replace("{0}", package is null ? AnyPackage : $"\"{package}\"", StringComparison.Ordinal);

    public override string ToString() => Title;
}

/// <summary>One example per tool of the local MCP server, in the order of the work. All start the same, so that every client finds the server.</summary>
public static class AiPrompts
{
    public static IReadOnlyList<AiPrompt> All { get; } =
    [
        new("ipt_info", "List packages", "IntunePrepTool: list my packages."),
        new("ipt_inspect", "Summarize package", "IntunePrepTool: summarize {0}."),
        new("ipt_create", "Create package", "IntunePrepTool: create a package from [setup file]."),
        new("ipt_update", "Update package", "IntunePrepTool: update {0} to [new setup file]."),
        new("ipt_exe_uninstall", "Find EXE uninstall", "IntunePrepTool: find the uninstall command for {0}."),
        new("ipt_capture", "Set up app in Sandbox", "IntunePrepTool: let me set up the app of {0} in the Sandbox."),
        new("ipt_validate", "Check package", "IntunePrepTool: is {0} ready to build?"),
        new("ipt_build", "Build package", "IntunePrepTool: build {0}."),
        new("ipt_test", "Test in Sandbox", "IntunePrepTool: test {0} in the Sandbox."),
        new("ipt_status", "Show job status", "IntunePrepTool: how is the current job going?"),
        new("ipt_plan_upload", "Show upload plan", "IntunePrepTool: show the upload plan for {0}."),
        new("ipt_publish", "Upload to Intune", "IntunePrepTool: upload {0} to [tenant]."),
        new("ipt_change_assignments", "Assign app", "IntunePrepTool: assign {0} to [group] as [required or available]."),
        new("ipt_document", "Create Word document", "IntunePrepTool: create the documentation for {0}."),
        new("ipt_library_list", "Search library", "IntunePrepTool: find [name] in the library."),
        new("ipt_library_status", "Show versions in tenants", "IntunePrepTool: which versions of [name] do my tenants have?"),
        new("ipt_library_add", "Add to library", "IntunePrepTool: add {0} to the library."),
        new("ipt_library_import", "Setup file to library", "IntunePrepTool: package [setup file] and add it to the library."),
        new("ipt_library_import_folder", "Folder to library", "IntunePrepTool: add all installers in [folder] to the library.")
    ];

    public static IEnumerable<AiPrompt> For(AiAccess access, AiLibrary? library = null) => All.Where(p => McpTools.For(access, library).Contains(p.Tool));
}
