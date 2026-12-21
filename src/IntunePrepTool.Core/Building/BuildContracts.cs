using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Building;

// ---------------------------------------------------------------------------------------------
// Contracts for the build pipeline. These are implemented in later steps; the UI already talks
// to these interfaces so new functionality plugs in without changing menus or screens.
//
//   PackageProject.GetWin32Apps()  ──► 1 app (System or User) or 2 apps (System + User)
//   per Win32AppDefinition:
//      IScriptGenerator ──► <package>\<System|User>\source: install.ps1 / uninstall.ps1 / detection.ps1
//                           └─ one IComponentScriptWriter per ComponentKind
//      IIntuneWinBuilder (IntuneWinAppUtil.exe) ──► <package>\<System|User>\output\install.intunewin
//      IIntuneUploader (IntuneWin32App module) ──► Win32 app in Intune
//                       (User app gets a dependency on the System app when configured)
// ---------------------------------------------------------------------------------------------

/// <summary>Collects the PowerShell lines for one generated script.</summary>
public sealed class ScriptBuilder
{
    internal static string Quote(string text) => "'" + System.Text.RegularExpressions.Regex.Replace(
        text, "['\u2018\u2019\u201A\u201B]", "$0$0") + "'";

    private readonly List<string> _lines = [];
    internal Dictionary<string, byte[]> ActionFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<ScriptStep> Steps { get; } = [];
    private string? _stepFile;

    internal void AddActionFile(string name, byte[] bytes)
    {
        ActionFiles.Add(name, bytes);
        _stepFile = name;
    }

    internal void WriteStep(PackageComponent component, Action write)
    {
        var firstLine = _lines.Count;
        _stepFile = null;
        write();
        if (_lines.Count == firstLine) return;
        while (firstLine < _lines.Count && _lines[firstLine].Length == 0) firstLine++;
        Steps.Add(new ScriptStep(component.Title, firstLine, _stepFile));
    }
    private int _indent;

    public ScriptBuilder Line(string text = "")
    {
        _lines.Add(text.Length == 0 ? string.Empty : new string(' ', _indent * 4) + text);
        return this;
    }

    public ScriptBuilder Comment(string text) => Line("# " + text);

    public IDisposable Indent()
    {
        _indent++;
        return new Unindent(this);
    }

    public override string ToString() => string.Join(Environment.NewLine, _lines) + Environment.NewLine;

    private sealed class Unindent(ScriptBuilder owner) : IDisposable
    {
        public void Dispose() => owner._indent--;
    }
}

/// <summary>Writes the install/uninstall part for one component type.</summary>
public interface IComponentScriptWriter
{
    ComponentKind Kind { get; }

    /// <summary>Files that must be copied into the package source folder (MSI, scripts, icons, ...).</summary>
    IEnumerable<string> GetSourceFiles(PackageComponent component);

    void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project);
    void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project);
    // Exit 1 if this action is absent. Only the package generator emits success.
    void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project);
}

public sealed record ScriptStep(string Title, int LineIndex, string? ActionFile);

public sealed record GeneratedApp(
    Win32AppDefinition App,
    string SourceFolder,
    string InstallScript,
    string UninstallScript,
    string DetectionScript)
{
    public IReadOnlyList<ScriptStep> InstallSteps { get; init; } = [];
    public IReadOnlyList<ScriptStep> UninstallSteps { get; init; } = [];
    public string? LogoPath { get; init; }
}

public interface IScriptGenerator
{
    /// <summary>Creates the source folder of one Win32 app with all scripts and source files.</summary>
    GeneratedApp Generate(PackageProject project, Win32AppDefinition app, string packageFolder);
}

public interface IIntuneWinBuilder
{
    Task<string> BuildAsync(string sourceFolder, string setupFile, string outputFolder,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

public sealed record UploadRequest(
    PackageProject Project,
    Win32AppDefinition App,
    string IntuneWinFile,
    string TenantName,
    string? LogoPath,
    bool AvailableForAllUsers,
    bool RequiredForAllDevices,
    bool CopyAssignmentsFromPreviousVersion);

public interface IIntuneUploader
{
    Task UploadAsync(UploadRequest request, IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}
