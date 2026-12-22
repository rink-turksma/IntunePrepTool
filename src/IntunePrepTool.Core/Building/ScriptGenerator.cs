using System.Text;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

public sealed class ScriptGenerator : IScriptGenerator
{
    private readonly Dictionary<ComponentKind, IComponentScriptWriter> _writers;
    public string? UserLogFolder { get; init; }

    public ScriptGenerator(string? systemLogFolder = null, params IComponentScriptWriter[] additionalWriters)
    {
        IComponentScriptWriter msi = new MsiScriptWriter(context => context == InstallContext.User
            ? (string.IsNullOrWhiteSpace(UserLogFolder) ? Customer.DefaultUserLogFolder : UserLogFolder)
            : (string.IsNullOrWhiteSpace(systemLogFolder) ? Customer.DefaultSystemLogFolder : systemLogFolder));
        _writers = additionalWriters.Append(msi).Append(new PowerShellScriptWriter()).Append(new ExeScriptWriter())
            .Append(new ScheduledTaskScriptWriter()).Append(new FileFolderScriptWriter())
            .Append(new ShortcutScriptWriter()).Append(new RegistryScriptWriter()).Append(new MsixScriptWriter())
            .Append(new PackageManagerScriptWriter(ComponentKind.Winget))
            .Append(new PackageManagerScriptWriter(ComponentKind.Chocolatey)).ToDictionary(writer => writer.Kind);
    }

    public bool Supports(ComponentKind kind) => _writers.ContainsKey(kind);
    internal IEnumerable<string> InputFiles(PackageComponent component) => _writers[component.Kind].GetSourceFiles(component);

    public GeneratedApp Generate(PackageProject project, Win32AppDefinition app, string packageFolder) =>
        Generate(project, app, packageFolder, false);

    public GeneratedApp GenerateInstallTest(PackageProject project, Win32AppDefinition app, string packageFolder) =>
        Generate(project, app, packageFolder, true);

    public static IEnumerable<ValidationIssue> Issues(PackageComponent component, bool installTest) =>
        installTest && component is ExeComponent exe ? exe.ValidateInstall() : component.Validate();

    public GeneratedApp Generate(PackageProject project, Win32AppDefinition app, string packageFolder, bool installTest,
        CancellationToken token = default, IProgress<string>? progress = null)
    {
        var copy = new SourceCopy(token, progress);
        copy.Check();
        if (project.SourceFolderFor(app.Target) is { } editable) SourceCopy.RemoveLeftovers(editable, token);
        if (Path.GetDirectoryName(Path.GetFullPath(packageFolder)) is { } builds) SourceCopy.RemoveLeftovers(builds, token);
        if (app.Components.Count == 0) throw new InvalidOperationException("No actions to generate.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var install = Start(app);
        var uninstall = Start(app);
        var detection = new ScriptBuilder().Comment($"Detection of {string.Concat(app.DisplayName.Where(c => !char.IsControl(c)))}. Detected: exit code 0 with output. The first check that fails is reported.")
            .Line("$ErrorActionPreference = 'Stop'")
            .Line("$check = 'package'")
            .Line("function Exit-NotDetected { Write-Output \"Not detected: $check\"; exit 1 }");
        copy.Run(() => { foreach (var component in app.Components) Collect(component); });
        void Collect(PackageComponent component)
        {
            copy.Check();
            if (component.Target != app.Target)
                throw new InvalidOperationException("Action does not belong to this app.");
            if (!_writers.TryGetValue(component.Kind, out var writer))
                throw new NotSupportedException($"Script generation is not available for {component.Kind}. No actions were skipped.");
            var error = Issues(component, installTest).FirstOrDefault(i => i.Severity == ValidationSeverity.Error);
            if (error != null) throw new InvalidOperationException($"{component.Title}: {error.Message}");
            foreach (var file in writer.GetSourceFiles(component))
            {
                if (!File.Exists(file)) throw new FileNotFoundException($"Source file not found: {file}", file);
                var name = Path.GetFileName(file);
                if (!files.TryAdd(name, file) && !string.Equals(files[name], file, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Two source files use the same name: {name}. Rename one before generating.");
            }
        }

        var root = Path.Combine(packageFolder, app.SourceFolderName);
        var source = Path.Combine(root, "source");
        copy.Run(() =>
        {
            if (Directory.Exists(source)) throw new IOException($"Source folder already exists: {source}");
            Directory.CreateDirectory(root);
        });
        var staging = Directory.CreateDirectory(Path.Combine(root, $".staging-{Guid.NewGuid():N}")).FullName;
        string? pendingLogo = null;
        GeneratedApp result = null!;
        try
        {
            copy.Run(() =>
            {
                if (project.SourceFolderFor(app.Target) is { } folder)
                    PackageSources.CopyExtras(folder, staging, files, copy: copy);
                foreach (var (name, path) in files) copy.Copy(path, Path.Combine(staging, name));
                copy.Finish();
                progress?.Report("Generating PowerShell scripts…");

                // Resolve file actions against the exact payload that will be shipped.
                var fileActions = new FileFolderScriptWriter(staging, token);
                IComponentScriptWriter Writer(PackageComponent component) =>
                    component.Kind == ComponentKind.FileFolder ? fileActions : _writers[component.Kind];
                PackageRegistration.WriteStart(install, project, app);
                PackageRegistration.WriteDetection(detection, project, app);
                foreach (var component in app.Components)
                {
                    copy.Check();
                    if (component is MsixComponent { Metadata: { } metadata } msix &&
                        MsixMetadata.Read(Path.Combine(staging, Path.GetFileName(msix.PackagePath))) != metadata)
                        throw new InvalidOperationException($"{msix.Title}: the MSIX manifest changed. Reload the metadata before building.");
                    var writer = Writer(component);
                    install.WriteStep(component, () => writer.WriteInstall(install, component, project));
                    var title = $"{component.Descriptor.DisplayName}: {component.Title}";
                    detection.Line().Comment(string.Concat(title.Select(c => char.IsControl(c) ? ' ' : c))).Line($"$check = {ScriptBuilder.Quote(title)}");
                    writer.WriteDetection(detection, component, project);
                }
                if (install.Steps.Count == 0) detection.Comment("Uninstall-only package has no installed state.").Line("exit 1");
                else PackageRegistration.WriteCompleted(install, project, app);
                if (!installTest)
                    foreach (var component in app.Components.Reverse())
                    {
                        copy.Check();
                        uninstall.WriteStep(component, () => Writer(component).WriteUninstall(uninstall, component, project));
                    }
                if (!installTest && install.Steps.Count > 0) PackageRegistration.WriteRemoved(uninstall, project, app);

                foreach (var (name, bytes) in install.ActionFiles.Concat(uninstall.ActionFiles))
                {
                    using var output = new FileStream(Path.Combine(staging, name), FileMode.CreateNew);
                    output.Write(bytes);
                }
                string Save(string name, ScriptBuilder script)
                {
                    copy.Check();
                    File.WriteAllText(Path.Combine(staging, name), script.ToString(), Encoding.UTF8);
                    return Path.Combine(source, name);
                }

                result = new GeneratedApp(app, source,
                    Save("install.ps1", Finish(install)),
                    installTest ? string.Empty : Save("uninstall.ps1", Finish(uninstall)),
                    Save("detection.ps1", detection.Line().Line("Write-Output 'Installed'").Line("exit 0")))
                {
                    InstallSteps = install.Steps.ToArray(),
                    UninstallSteps = uninstall.Steps.ToArray()
                };
                copy.Check();
                if (project.CompanyPortalLogoPng is { Length: > 0 } logo)
                {
                    var logoPath = Path.Combine(root, "output", "logo.png");
                    Directory.CreateDirectory(Path.GetDirectoryName(logoPath)!);
                    using var output = new FileStream(logoPath, FileMode.CreateNew);
                    pendingLogo = logoPath;
                    output.Write(logo);
                    result = result with { LogoPath = logoPath };
                }
            });
            SourceCopy.PublishDirectory(staging, source, token);
            pendingLogo = null;
            return result;
        }
        finally
        {
            try { if (pendingLogo != null) File.Delete(pendingLogo); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { progress?.Report($"Could not remove {pendingLogo}: {ex.Message}"); }
            finally { SourceCopy.RemoveStaging(staging, progress); }
        }
    }

    private static ScriptBuilder Start(Win32AppDefinition app)
    {
        var script = new ScriptBuilder();
        WriteBitnessGuard(script, app.Architecture);
        script.Line("$ErrorActionPreference = 'Stop'").Line("$restartRequired = $false");
        if (app.Components.Any(c => c is ExeComponent))
            ProcessTreeWait.WriteFunction(script);
        return script;
    }

    /// <summary>
    /// Intune starts install commands in a 32-bit process by default. The package must always run in
    /// its own bitness (registry redirection, Program Files), so the entry script relaunches itself
    /// in the matching Windows PowerShell and passes the exit code on.
    /// </summary>
    internal static void WriteBitnessGuard(ScriptBuilder script, PackageArchitecture architecture)
    {
        if (architecture == PackageArchitecture.X64)
        {
            script.Comment("64-bit package: relaunch in 64-bit Windows PowerShell when started as a 32-bit process.")
                .Line("if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {")
                .Line("    $engine = Join-Path $env:SystemRoot 'Sysnative\\WindowsPowerShell\\v1.0\\powershell.exe'");
        }
        else
        {
            script.Comment("32-bit package: relaunch in 32-bit Windows PowerShell when started as a 64-bit process.")
                .Line("if ([Environment]::Is64BitProcess) {")
                .Line("    $engine = Join-Path $env:SystemRoot 'SysWOW64\\WindowsPowerShell\\v1.0\\powershell.exe'");
        }
        script.Line("    & $engine -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath")
            .Line("    exit $LASTEXITCODE")
            .Line("}")
            .Line($"Write-Output 'Package bitness: {architecture.DisplayName()}'");
    }

    private static ScriptBuilder Finish(ScriptBuilder script) => script.Line()
        .Line("if ($restartRequired) { exit 3010 }").Line("exit 0");
}
