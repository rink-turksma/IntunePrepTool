using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Documentation;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Sandbox;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Mcp;

internal sealed record SandboxOutcome(SandboxTestResult Result, IReadOnlyList<SandboxStep> Steps, bool Restart);

/// <summary>What the actions need from this PC. Replaceable in tests.</summary>
internal sealed record ActionServices(
    ICustomerRepository Customers,
    Func<string, MsiMetadata> ReadMsi,
    Func<IIntuneWinBuilder?> Builder,
    Func<bool> SandboxAvailable,
    Func<SandboxApp, IProgress<string>, CancellationToken, Task<SandboxOutcome>> Test,
    Func<SandboxApp, IProgress<string>, CancellationToken, Task<InstallOutcome>> Install,
    Func<string, ExeMetadata> ReadExe,
    Func<string, MsixMetadata> ReadMsix,
    ITenantRepository Tenants,
    Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>>? AskUser,
    Func<AssignmentRequest, CancellationToken, Task<AssignmentOutcome>>? AskAssignments,
    Func<string?> DocumentTemplate,
    Func<CaptureRequest, CaptureLink, CancellationToken, Task<CaptureOutcome>>? Capture)
{
    /// <summary>The library that the user chose in IntunePrepTool, read each time.</summary>
    public Func<LibraryLocation?> Library { get; init; } = () => null;
    public Func<LibraryLocation, LibraryWriter> Edit { get; init; } = LibraryWriter.Acquire;

    public static ActionServices ForThisPc() => new(new JsonCustomerRepository(), MsiMetadata.Read,
        () => IntuneWinBuilder.FindTool(AppPaths.ToolsFolder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntunePrepTool"))
            is { } tool ? new IntuneWinBuilder(tool) : null,
        () => WindowsSandboxPrerequisite.IsAvailable, TestInSandboxAsync, InstallInSandboxAsync, ExeMetadata.Read, MsixMetadata.Read, new JsonTenantRepository(),
        // The small server for tests has no windows.
        Program is { } exe ? (request, ct) => AskUserAsync<ApprovalRequest, ApprovalOutcome>(exe, ApprovalRequest.Option, request, ct) : null,
        Program is { } same ? (request, ct) => AskUserAsync<AssignmentRequest, AssignmentOutcome>(same, AssignmentRequest.Option, request, ct) : null,
        () => AppSettings.Load().DocumentTemplate, // read each time: the user can choose another one
        Program is { } window ? (request, link, ct) => CaptureAsync(window, request, link, ct) : null) { Library = () => AppSettings.Load().Library };

    private static string? Program => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "IntunePrepTool" ? Environment.ProcessPath : null;

    /// <summary>
    /// Opens the window of a request in a process of its own, so it does not end with the AI client. The answer comes back in a file.
    /// Nothing in the request can press the button.
    /// </summary>
    private static async Task<TOutcome> AskUserAsync<TRequest, TOutcome>(string exe, string option, TRequest request, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("IntunePrepTool-request-").FullName;
        var file = Path.Combine(folder, "request.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(request), ct).ConfigureAwait(false);
        using var window = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = true, ArgumentList = { option, file }
        }) ?? throw new IOException("The window did not start.");
        await window.WaitForExitAsync(ct).ConfigureAwait(false); // cancelled: the window stays, the user decides there
        try
        {
            return JsonSerializer.Deserialize<TOutcome>(await File.ReadAllTextAsync(Path.Combine(folder, ApprovalRequest.ResultFile), ct).ConfigureAwait(false))!;
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The capture window runs in a process of its own: the work of the user must not get lost when the AI client closes.
    /// Its state and the steps of the user go through small files.
    /// </summary>
    private static async Task<CaptureOutcome> CaptureAsync(string exe, CaptureRequest request, CaptureLink link, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("IntunePrepTool-capture-").FullName;
        var file = Path.Combine(folder, "request.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(request), ct).ConfigureAwait(false);
        using var window = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = true, ArgumentList = { CaptureRequest.Option, file }
        }) ?? throw new IOException("The window did not start.");
        link.Connect(step => step.Write(folder));
        while (!window.HasExited)
        {
            if (CaptureState.Read(folder) is { } state) link.Report(state);
            await Task.Delay(400, ct).ConfigureAwait(false); // cancelled: the window stays, the user decides there
        }
        try { return JsonSerializer.Deserialize<CaptureOutcome>(await File.ReadAllTextAsync(Path.Combine(folder, CaptureRequest.ResultFile), ct).ConfigureAwait(false))!; }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<SandboxOutcome> TestInSandboxAsync(SandboxApp app, IProgress<string> output, CancellationToken ct)
    {
        using var session = await StartAsync(app, output, ct).ConfigureAwait(false);
        var test = new SandboxTest(session.Channel);
        var result = await test.InstallAsync(output, ct).ConfigureAwait(false);
        if (result.Success) result = await test.UninstallAsync(output, ct).ConfigureAwait(false);
        return new(result, test.Steps, test.RestartNeeded);
    }

    /// <summary>Only installs, and compares the installed apps before and after.</summary>
    private static async Task<InstallOutcome> InstallInSandboxAsync(SandboxApp app, IProgress<string> output, CancellationToken ct)
    {
        using var session = await StartAsync(app, output, ct).ConfigureAwait(false);
        var test = new SandboxTest(session.Channel) { CompareApps = true };
        var result = await test.InstallAsync(output, ct).ConfigureAwait(false);
        return new(test.Installed, result.Text, test.Installed ? await test.FindUninstallAsync(ct).ConfigureAwait(false) : []);
    }

    private static async Task<SandboxSession> StartAsync(SandboxApp app, IProgress<string> output, CancellationToken ct)
    {
        await SandboxSession.Closing.WaitAsync(ct).ConfigureAwait(false);
        var session = SandboxSession.Create(new SandboxOptions { Apps = [app], Network = AppSettings.Load().SandboxNetwork }, ct: ct, progress: output);
        try
        {
            await session.StartAsync(ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
}

/// <summary>The installation of an EXE in a clean Windows, with the uninstall entries that it added.</summary>
internal sealed record InstallOutcome(bool Installed, string Text, IReadOnlyList<UninstallSuggestion> Found);

/// <summary>The connection with a running capture window.</summary>
internal sealed class CaptureLink(Action<CaptureState> changed)
{
    private Action<CaptureStep>? _send;
    private int _steps;

    public CaptureState? State { get; private set; }

    public void Connect(Action<CaptureStep> send) => _send = send;

    public void Report(CaptureState state)
    {
        if (state == State) return;
        State = state;
        changed(state);
    }

    public void Send(string step) => _send!(new(step, Interlocked.Increment(ref _steps)));
}

/// <summary>What a client gives for a new action, or for a new version of one.</summary>
internal sealed record ActionInput(string? File = null, string? Code = null, string? Uninstall = null, string? UninstallCode = null, string? Arguments = null, IReadOnlyList<string>? Files = null)
{
    public bool Any => new[] { File, Code, Uninstall, UninstallCode, Arguments }.Any(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>
/// Create, update, check, build and test packages below one folder. Answers hold our own short texts, names and relative
/// paths: never script text, arguments or messages that can contain them. Nothing is installed on this PC.
/// </summary>
internal sealed partial class PackageActions(PackageInspector packages, ActionServices pc, AiLibrary? library = null)
{
    private const int MaxIssues = 16;
    private string Root => packages.Root;

    /// <summary>A problem with a text of our own that the client may see.</summary>
    private sealed class ActionException(string error, string? next = null, params string[] fields) : Exception(error)
    {
        public JsonObject Answer()
        {
            var data = new JsonObject { ["error"] = Message };
            if (fields.Length > 0) data["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]);
            if (next is not null) data["next"] = next;
            return data;
        }
    }

    public static (JsonElement Data, bool Failed) Run(Func<JsonObject> action)
    {
        try { return (JsonSerializer.SerializeToElement(action()), false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var data = Failure(ex);
            data.Remove("state");
            return (JsonSerializer.SerializeToElement(data), true);
        }
    }

    internal static JsonObject Failure(Exception ex)
    {
        // Messages of Windows and of the package code can hold paths or script text.
        const string open = "Open the package in IntunePrepTool and do this step there for the details.";
        var data = ex switch
        {
            ActionException own => own.Answer(),
            LibraryStorageException refused => OfLibrary(refused).Answer(),
            FileNotFoundException or DirectoryNotFoundException => new ActionException("A file or folder of this package is missing.", "Run ipt_validate.").Answer(),
            UnauthorizedAccessException => new ActionException("No access to a file or folder of this package.", "Close programs that use it and check the permissions.").Answer(),
            SandboxClosedException => new ActionException("Windows Sandbox was closed before the test was ready.", "Start the test again and leave the Sandbox open.").Answer(),
            IOException => new ActionException("A file could not be read or written.", open).Answer(),
            _ => new ActionException("This step failed.", open).Answer()
        };
        data["state"] = "failed";
        return data;
    }

    private string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    private (PackageProject Project, string Digest) Load(string relative)
    {
        var loaded = packages.Load(relative);
        if (loaded.Project is not { } project) throw new ActionException(loaded.Error!.Value.GetProperty("error").GetString()!);
        return (project, loaded.Digest);
    }

    // ---- Create and update ------------------------------------------------------------------------------------------

    private static readonly string[] MsixTypes = [".msix", ".appx", ".msixbundle", ".appxbundle"];

    private static ComponentKind? KindOf(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".msi" => ComponentKind.Msi, ".exe" => ComponentKind.Exe, ".ps1" => ComponentKind.PowerShellScript,
        ".msix" or ".appx" or ".msixbundle" or ".appxbundle" => ComponentKind.Msix, _ => null
    };

    /// <summary>A file below the package folder, or else in the Downloads folder of the customer.</summary>
    private string Source(string relative, Customer? customer, string field)
    {
        var extension = Path.GetExtension(relative);
        var file = extension.Length > 1 ? PackageFolder.Find(Root, relative, extension) : null;
        if (file is null && extension.Length > 1 && customer?.DownloadFolder is { Length: > 0 } downloads && Path.IsPathFullyQualified(downloads))
            file = PackageFolder.Find(downloads, relative, extension);
        return file?.FullName ?? throw new ActionException("A file was not found.", "Use a relative path in the package folder or in the Downloads folder of the customer.", field);
    }

    private static string Script(string file, string field)
    {
        try { return PowerShellScriptComponent.ReadScript(file); }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.DecoderFallbackException) { throw new ActionException("This is not a readable PowerShell script.", "Use a .ps1 file saved as UTF-8.", field); }
    }

    /// <summary>What a file says about itself, and how it goes into an action. Everything that can fail happens before a package changes.</summary>
    private sealed record Prepared(ComponentKind Kind, string Name, string Version, string Publisher, Action<PackageComponent> Fill, IReadOnlyList<string> Extras, List<string> Notes);

    private Prepared Prepare(ActionInput input, Customer? customer, InstallContext context, ComponentKind? expected = null)
    {
        if (!string.IsNullOrWhiteSpace(input.File) && !string.IsNullOrWhiteSpace(input.Code)) throw new ActionException("Give either file or code.", null, "file", "code");
        var kind = !string.IsNullOrWhiteSpace(input.File) ? KindOf(input.File) : ComponentKind.PowerShellScript;
        if (kind is null) throw new ActionException("This file type is not supported.", "Use an .msi, .exe, .msix, .appx, a bundle or a .ps1.", "file");
        if (expected is { } old && old != kind) throw new ActionException($"This action is of the type {old}.", "Give a file of the same type, or make a new package with ipt_create.", "file");
        if (kind != ComponentKind.PowerShellScript && !string.IsNullOrWhiteSpace(input.UninstallCode)) throw new ActionException("Only a PowerShell action takes uninstall code.", null, "uninstall_code");
        if (kind != ComponentKind.Exe && !string.IsNullOrWhiteSpace(input.Arguments)) throw new ActionException("Only an EXE takes arguments here.", "Leave them out. Other arguments can be set in IntunePrepTool.", "arguments");
        if (kind is ComponentKind.Msi or ComponentKind.Msix && !string.IsNullOrWhiteSpace(input.Uninstall)) throw new ActionException("The uninstall of this type is known already.", "Leave out uninstall.", "uninstall");
        var file = string.IsNullOrWhiteSpace(input.File) ? null : Source(input.File, customer, "file");
        var extras = (input.Files ?? []).Select(f => Source(f, customer, "files")).ToList();
        if (extras.Append(file).OfType<string>().Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != extras.Count + (file is null ? 0 : 1))
            throw new ActionException("All files need a different name.", null, "files");
        var notes = new List<string>();
        switch (kind)
        {
            case ComponentKind.Msi:
                var msi = Msi(file!);
                var transforms = extras.Where(f => Path.GetExtension(f).Equals(".mst", StringComparison.OrdinalIgnoreCase)).ToList();
                if (transforms.Count > 1) throw new ActionException("Give at most one .mst.", null, "files");
                return new(ComponentKind.Msi, msi.Name, msi.Version, msi.Manufacturer, c =>
                {
                    var action = (MsiComponent)c;
                    (action.MsiPath, action.ProductCode, action.ProductVersion) = (file!, msi.Code, msi.Version);
                    if (transforms.Count == 1) action.MstPath = transforms[0];
                }, [.. extras.Except(transforms)], notes);
            case ComponentKind.Msix:
                MsixMetadata msix;
                try { msix = pc.ReadMsix(file!); }
                catch (InvalidDataException) { throw new ActionException("This is not a readable MSIX or Appx package.", "Check the file.", "file"); }
                var dependencies = extras.Where(f => MsixTypes.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
                if (!System.Text.RegularExpressions.Regex.IsMatch(msix.Architectures, "x86|x64|neutral", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) notes.Add("This package is for ARM only.");
                notes.Add("Windows installs an MSIX only when it trusts its signature. The Sandbox test shows that for a public certificate; your own certificate must be on the devices.");
                return new(ComponentKind.Msix, msix.Name, msix.ApplicationVersion ?? msix.Version, Common(msix.Publisher), c =>
                {
                    var action = (MsixComponent)c;
                    action.SelectPackage(file!, msix);
                    if (dependencies.Count > 0) action.DependencyPaths = dependencies;
                }, [.. extras.Except(dependencies)], notes);
            case ComponentKind.Exe:
                ExeMetadata exe;
                try { exe = pc.ReadExe(file!); }
                catch (InvalidDataException) { throw new ActionException("This is not a Windows program.", "Check the file.", "file"); }
                var manifest = Manifest(file!);
                var arguments = input.Arguments?.Trim() is { Length: > 0 } given ? given
                    : (manifest ?? new WingetManifest(null, null, null, null, null, null) { InstallerType = exe.InstallerType }).InstallArguments;
                if (arguments is null && expected is null)
                    throw new ActionException("The silent install arguments of this EXE are not known.", "Look them up for this product or ask the user, and give arguments.", "arguments");
                if (string.IsNullOrWhiteSpace(input.Arguments) && expected is null)
                    notes.Add(manifest?.InstallArguments is not null ? "The silent arguments come from the WinGet manifest next to the EXE." : $"Recognized as {exe.InstallerType}: its usual silent arguments are used.");
                var uninstall = string.IsNullOrWhiteSpace(input.Uninstall) ? null : Uninstall(input.Uninstall, file!, context);
                return new(ComponentKind.Exe, manifest?.Name ?? exe.Name, manifest?.Version ?? exe.Version, manifest?.Publisher ?? exe.Publisher, c =>
                {
                    var action = (ExeComponent)c;
                    action.ExePath = file!;
                    if (expected is null || !string.IsNullOrWhiteSpace(input.Arguments)) action.InstallArguments = arguments!;
                    uninstall?.Invoke(action);
                }, extras, notes);
            default:
                var install = file is null ? input.Code : Script(file, "file");
                var remove = string.IsNullOrWhiteSpace(input.Uninstall) ? input.UninstallCode : Script(Source(input.Uninstall, customer, "uninstall"), "uninstall");
                if (string.IsNullOrWhiteSpace(install) && string.IsNullOrWhiteSpace(remove)) throw new ActionException("There is no script.", "Give a .ps1 with file, or code.", "file", "code");
                if (string.IsNullOrWhiteSpace(remove) && expected is null) notes.Add("There is no uninstall script: an uninstall only removes the detection of this package.");
                notes.Add("Detection is a marker that the package writes after the script ends with exit code 0. Let the script stop with another exit code when something fails.");
                return new(ComponentKind.PowerShellScript, file is null ? "" : Path.GetFileNameWithoutExtension(file), "1.0.0", "", c =>
                {
                    var action = (PowerShellScriptComponent)c;
                    if (!string.IsNullOrWhiteSpace(install))
                    {
                        action.SetCode(false, install);
                        action.InstallFileName = file is null ? null : Path.GetFileName(file);
                    }
                    if (!string.IsNullOrWhiteSpace(remove))
                    {
                        action.SetCode(true, remove);
                        action.UninstallFileName = string.IsNullOrWhiteSpace(input.Uninstall) ? null : Path.GetFileName(input.Uninstall);
                    }
                }, extras, notes);
        }
    }

    /// <summary>CN of a certificate subject.</summary>
    private static string Common(string subject) =>
        System.Text.RegularExpressions.Regex.Match(subject, "(?:^|,\\s*)CN=(?:\"([^\"]+)\"|([^,]+))") is { Success: true } match ? (match.Groups[1].Value + match.Groups[2].Value).Trim() : subject;

    /// <summary>The manifest that "winget download" writes next to an installer.</summary>
    private static WingetManifest? Manifest(string installer)
    {
        var file = Path.ChangeExtension(installer, ".yaml");
        try { return File.Exists(file) ? WingetManifest.Read(file) : null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A silent uninstall command: the setup EXE itself with arguments, an installed program, or msiexec with a ProductCode.</summary>
    private static Action<ExeComponent> Uninstall(string command, string setup, InstallContext context)
    {
        command = command.Trim();
        var name = System.Text.RegularExpressions.Regex.Match(command, "^(?:\"([^\"\\\\/:]+\\.exe)\"|([^\"\\\\/:]+?\\.exe))\\s+(\\S.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        if (name.Success && !(name.Groups[1].Value + name.Groups[2].Value).Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!(name.Groups[1].Value + name.Groups[2].Value).Equals(Path.GetFileName(setup), StringComparison.OrdinalIgnoreCase)) throw Wrong();
            return exe =>
            {
                exe.UninstallMode = ExeUninstallMode.SameExe;
                exe.UninstallArguments = name.Groups[3].Value;
                exe.UninstallExePath = exe.ProductCode = exe.DetectionKey = exe.DetectionView = null;
            };
        }
        if (UninstallDiscovery.FromCommand(command, context) is not { } found) throw Wrong();
        return exe =>
        {
            exe.UninstallMode = found.Mode;
            exe.UninstallExePath = found.Mode == ExeUninstallMode.OtherExe ? found.Target : null;
            exe.ProductCode = found.Mode == ExeUninstallMode.MsiExec ? found.Target : null;
            exe.UninstallArguments = found.Arguments;
            exe.DetectionKey = exe.DetectionView = null; // detection by the marker of the package
        };

        static ActionException Wrong() => new("This uninstall command cannot be used.",
            "Give the setup EXE of this package with arguments, a program with its full path (%ProgramFiles% is allowed) and arguments, or msiexec /x with a ProductCode.", "uninstall");
    }

    private MsiMetadata Msi(string file)
    {
        MsiMetadata data;
        try { data = pc.ReadMsi(file); }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException) { throw new ActionException("Windows Installer cannot read this MSI.", "Check the file.", "file"); }
        if (!Guid.TryParse(data.Code, out var code) || code == Guid.Empty) throw new ActionException("The MSI has no valid ProductCode.", "Check the file.", "file");
        return data;
    }

    public JsonObject Create(ActionInput input, string? customerName, string? app, string? name, string? version, string? publisher)
    {
        Customer? customer = null;
        // Somebody without a customer in mind must be able to say so; otherwise the question keeps coming back.
        var none = customerName?.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) == true && pc.Customers.Find("none") is null;
        if (!none && !string.IsNullOrWhiteSpace(customerName))
            customer = pc.Customers.Find(customerName.Trim()) ??
                throw new ActionException("Unknown customer.", "Use the exact name from Settings, Organizations in IntunePrepTool.", "customer");
        else if (!none && pc.Customers.GetAll().Count > 0) throw new ActionException("Choose the customer.", "Ask the user for the customer name. When it is for no customer, give customer \"none\".", "customer");
        // Provisioning an MSIX for all users needs a 64-bit process.
        var target = input.File is { } given && KindOf(given) == ComponentKind.Msix ? new(InstallContext.System, PackageArchitecture.X64) : PackageProject.DefaultVariant;
        if (!string.IsNullOrWhiteSpace(app) && (!AppTarget.TryParse(app, out target) || !PackageProject.AllVariants.Contains(target)))
            throw new ActionException("Unknown app type.", "Use System-x86, System-x64, User-x86 or User-x64.", "app");
        var ready = Prepare(input, customer, target.Context);
        if (ready.Kind == ComponentKind.Msix && target == new AppTarget(InstallContext.System, PackageArchitecture.X86))
            throw new ActionException("An MSIX for all users needs a 64-bit app.", "Use System-x64 or a User type.", "app");
        name = string.IsNullOrWhiteSpace(name) ? ready.Name : name.Trim();
        version = string.IsNullOrWhiteSpace(version) ? ready.Version : version.Trim();
        if (name.Length == 0) throw new ActionException("There is no product name.", "Ask the user for a package name.", "name");
        if (version.Length == 0) throw new ActionException("There is no product version.", "Ask the user for the version.", "version");
        PackageProject project;
        try
        {
            project = PackageCreation.Create(new(ready.Kind, target, name, version, string.IsNullOrWhiteSpace(publisher) ? ready.Publisher : publisher.Trim(), customer?.Name, ready.Fill, ready.Extras), Root);
        }
        catch (InvalidOperationException) { throw new ActionException("The package name and version must form a valid folder name.", "Give another name or version.", "name", "version"); }
        catch (IOException) when (Directory.Exists(Path.Combine(Root, $"{name} {version}")))
        {
            throw new ActionException("A package with this name and version already exists.", "Use ipt_update for a new version, or give another name or version.", "name", "version");
        }
        var result = new JsonObject
        {
            ["schema"] = 1, ["path"] = Relative(project.FilePath!), ["name"] = project.Name, ["version"] = project.Version,
            ["customer"] = project.CustomerName, ["app"] = target.Key, ["action"] = ready.Kind.ToString()
        };
        if (ready.Notes.Count > 0) result["notes"] = new JsonArray([.. ready.Notes.Select(n => (JsonNode)n)]);
        result["next"] = Open(project) is null ? "Run ipt_build." : "Run ipt_exe_uninstall, then ipt_build.";
        return result;
    }

    public JsonObject Update(string path, string? version, ActionInput input, string? action)
    {
        var (original, _) = Load(path);
        CheckInputs(original);
        // Next to the old version, like the editor does.
        var parent = Path.GetDirectoryName(original.FilePath!)!;
        if (Path.GetFileName(parent).Equals(original.FullName, StringComparison.OrdinalIgnoreCase) && !SameFolder(parent, Root)) parent = Path.GetDirectoryName(parent)!;
        return UpdateFrom(original, parent, version, input, action);
    }

    private JsonObject UpdateFrom(PackageProject original, string parent, string? version, ActionInput input, string? action)
    {
        var customer = original.CustomerName is { } customerName ? pc.Customers.Find(customerName) : null;
        ActionReplacement? replacement = null;
        JsonObject? change = null;
        var notes = new JsonArray();
        if (input.Any)
        {
            var kind = input.File is { Length: > 0 } file ? KindOf(file) ?? throw new ActionException("This file type is not supported.", "Use a file of the same type as the action.", "file")
                : !string.IsNullOrWhiteSpace(input.Code) || !string.IsNullOrWhiteSpace(input.UninstallCode) ? ComponentKind.PowerShellScript
                : throw new ActionException("Give the new file as well.", null, "file");
            var actions = original.GetWin32Apps().SelectMany(a => a.Components.Select((c, i) => (Key: $"{a.Key}.{i + 1}.{c.Kind}", Action: c)))
                .Where(a => a.Action.Kind == kind).ToList();
            if (actions.Count == 0) throw new ActionException($"This package has no action of the type {kind}.", "Use a file of the same type, or make a new package with ipt_create.", "file");
            var names = string.Join(", ", actions.Take(8).Select(a => a.Key));
            if (string.IsNullOrWhiteSpace(action) && actions.Count > 1)
                throw new ActionException($"This package has several actions of this type: {names}.", "Choose one with action.", "action");
            var chosen = actions.FirstOrDefault(a => string.IsNullOrWhiteSpace(action) || a.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
            var old = chosen.Action ?? throw new ActionException("Unknown action.", $"Use one of: {names}.", "action");
            if (input.Files is { Count: > 0 }) throw new ActionException("Extra files cannot be replaced here.", "Change them in the source folder of the new version.", "files");
            var ready = Prepare(input, customer, old.Context, kind);
            foreach (var note in ready.Notes) notes.Add(note);
            var before = old switch { MsiComponent m => m.ProductVersion, MsixComponent x => x.Metadata?.ApplicationVersion ?? x.Metadata?.Version, _ => null };
            change = new JsonObject { ["action"] = chosen.Key };
            if (before is not null) change["from"] = before;
            if (kind != ComponentKind.PowerShellScript)
            {
                change["to"] = ready.Version;
                if (string.IsNullOrWhiteSpace(version)) version = ready.Version;
            }
            var lookAgain = false;
            switch (old)
            {
                case MsiComponent msi:
                    var data = Msi(Source(input.File!, customer, "file"));
                    if (string.Equals(msi.ProductCode, data.Code, StringComparison.OrdinalIgnoreCase)) notes.Add("The new MSI has the same ProductCode as the old one.");
                    if (OldName(msi.MsiPath) is { Length: > 0 } name && !name.Equals(data.Name, StringComparison.OrdinalIgnoreCase))
                        notes.Add("The product name in the new MSI differs from the old MSI. Check that it is the right installer.");
                    if (!string.IsNullOrWhiteSpace(msi.MstPath)) notes.Add("The MST transform was kept. Check that it fits the new MSI.");
                    if (!string.IsNullOrWhiteSpace(msi.MspPath)) notes.Add("The MSP patch was kept. It was made for the old MSI: check or remove it in IntunePrepTool.");
                    break;
                case MsixComponent msix:
                    var family = pc.ReadMsix(Source(input.File!, customer, "file")).FamilyName;
                    if (msix.PackageFamilyName is { Length: > 0 } known && !known.Equals(family, StringComparison.OrdinalIgnoreCase)) notes.Add("The new MSIX is another product or has another publisher. Check that it is the right package.");
                    if (msix.DependencyPaths.Count > 0) notes.Add("The dependencies were kept. Check that they fit the new MSIX.");
                    break;
                case ExeComponent exe when string.IsNullOrWhiteSpace(input.Uninstall):
                    // A ProductCode, and a key with the version in it, belong to the old version only.
                    lookAgain = exe.UninstallMode == ExeUninstallMode.MsiExec || exe.DetectionKey is { } key && original.Version.Trim() is { Length: > 0 } was && key.Contains(was, StringComparison.OrdinalIgnoreCase);
                    if (lookAgain) notes.Add("The uninstall settings belonged to the old version. Run ipt_exe_uninstall for the new one.");
                    break;
            }
            replacement = new(old.Id, c =>
            {
                ready.Fill(c);
                if (lookAgain && c is ExeComponent exe) Forget(exe);
            });
        }
        if (string.IsNullOrWhiteSpace(version)) throw new ActionException("Give the new version.", null, "version");
        if (version.Trim().Equals(original.Version.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ActionException("The package already has this version.", "Give another version.", "version");

        PackageProject project;
        try { project = PackageUpdate.Create(original, version, parent, replace: replacement); }
        catch (InvalidOperationException) { throw new ActionException("The new version could not be made.", "Use a version that is valid in a folder name and run ipt_validate on the original.", "version"); }
        catch (IOException) when (Directory.Exists(Path.Combine(parent, $"{original.Name} {version.Trim()}".Trim())))
        {
            throw new ActionException("This version already exists.", "Give another version.", "version");
        }
        var result = new JsonObject
        {
            ["schema"] = 1, ["path"] = Relative(project.FilePath!), ["name"] = project.Name, ["from"] = original.Version, ["to"] = project.Version
        };
        if (original.FilePath is { } from) result["original"] = Relative(from);
        if (change is not null) result["replaced"] = change;
        if (notes.Count > 0) result["notes"] = notes;
        result["next"] = (Open(project) is null ? "Run ipt_build." : "Run ipt_exe_uninstall, then ipt_build.") + " The original did not change.";
        return result;
    }

    // ---- Uninstall of an EXE ----------------------------------------------------------------------------------------

    private static bool Unknown(PackageComponent component) => component is ExeComponent { UninstallMode: ExeUninstallMode.Unconfigured };

    /// <summary>The first app with an EXE that has no uninstall settings yet.</summary>
    private static Win32AppDefinition? Open(PackageProject project) => project.GetWin32Apps().FirstOrDefault(a => a.Components.Any(Unknown));

    private static void Forget(ExeComponent exe)
    {
        exe.UninstallMode = ExeUninstallMode.Unconfigured;
        exe.UninstallArguments = "";
        exe.UninstallExePath = exe.ProductCode = exe.DetectionKey = exe.DetectionView = null;
    }

    /// <summary>What the last look found, per package file: with several entries the client chooses one in a second call.</summary>
    private readonly Dictionary<string, (string Digest, IReadOnlyList<UninstallSuggestion> Found)> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Installs the EXE in a new Windows Sandbox and takes over how Windows would uninstall and detect it.
    /// <paramref name="uninstall"/> is a silent command to use instead, or the name of one of the entries that were found.
    /// </summary>
    public Func<JobList.Job, Task<JsonObject>> ExeUninstall(string path, string? app, string? uninstall)
    {
        var (project, digest) = Load(path);
        var candidates = Choose(project, app).SelectMany(a => a.Components.OfType<ExeComponent>().Select(e => (App: a, Exe: e))).ToList();
        if (candidates.Count == 0) throw new ActionException("This package has no EXE action.", "MSI, MSIX and PowerShell need no extra uninstall settings.", "path");
        if (candidates.Count > 1 && candidates.Where(c => Unknown(c.Exe)).ToList() is { Count: 1 } open) candidates = open;
        if (candidates.Count > 1) throw new ActionException("This package has several EXE actions.", string.IsNullOrWhiteSpace(app) ? "Choose the app with app, or use Test install in IntunePrepTool." : "Use Test install in IntunePrepTool.", "app");
        var (chosen, exe) = candidates[0];
        var file = project.FilePath!;
        if (!string.IsNullOrWhiteSpace(uninstall))
        {
            if (_found.GetValueOrDefault(file) is { Found: { } known } last && last.Digest == digest &&
                known.Where(f => f.Entry.Name.Equals(uninstall.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } named)
                return _ => Task.FromResult(Use(named[0]));
            var set = Uninstall(uninstall, exe.ExePath, exe.Context);
            return _ =>
            {
                set(exe);
                return Task.FromResult(Keep(new JsonObject { ["state"] = "done", ["saved"] = true, ["detection"] = "marker of the package" }));
            };
        }
        CheckInputs(project);
        if (!pc.SandboxAvailable()) throw new ActionException("Windows Sandbox is not installed. Nothing was installed.", "Install it on the Prerequisites page of IntunePrepTool, or give a silent uninstall command with uninstall.");
        try { PackageBuild.Validate(project, chosen, installTest: true); }
        catch (InvalidOperationException) { throw new ActionException("This package is not complete.", "Run ipt_validate."); }
        return async job =>
        {
            job.Stage = $"installing {chosen.Key} in Windows Sandbox";
            var root = PackageBuild.NewFolder(project);
            var log = Path.Combine(root, "install-log.txt");
            var generated = await Task.Run(() => PackageBuild.Generator(project, pc.Customers).Generate(project, chosen, root, true, job.Stop.Token, null), job.Stop.Token).ConfigureAwait(false);
            InstallOutcome outcome;
            await using (var writer = new StreamWriter(log, append: false) { AutoFlush = true })
                outcome = await pc.Install(new SandboxApp(chosen.DisplayName, chosen.Context, generated.SourceFolder), new LogWriter(writer), job.Stop.Token).ConfigureAwait(false);
            if (!outcome.Installed)
                return new JsonObject
                {
                    ["state"] = "done", ["saved"] = false, ["result"] = outcome.Text, ["log"] = Relative(log),
                    ["next"] = "The installation itself did not work. Check the silent arguments: make the package again with other arguments."
                };
            // New entries first; an installer can also touch the entry of something that was there already.
            var found = outcome.Found.Where(f => f.Entry.Context == chosen.Context && f.Mode != ExeUninstallMode.Unconfigured).ToList();
            if (found.Any(f => f.IsNew)) found = [.. found.Where(f => f.IsNew)];
            if (found.Count == 1) return Use(found[0]);
            if (found.Count == 0)
                return new JsonObject
                {
                    ["state"] = "done", ["saved"] = false,
                    ["next"] = outcome.Found.Any(f => f.Entry.Context != chosen.Context)
                        ? $"The EXE installs for the other context than {chosen.Context}. Make the package with a {(chosen.Context == InstallContext.System ? "User" : "System")} app."
                        : "The EXE registered no uninstall. Give a silent uninstall command with uninstall, or ask the user."
                };
            _found[file] = (digest, found);
            return new JsonObject
            {
                ["state"] = "done", ["saved"] = false,
                ["found"] = new JsonArray([.. found.Take(12).Select(f => (JsonNode)new JsonObject { ["name"] = Label(f.Entry.Name), ["version"] = Label(f.Entry.Version), ["silent"] = f.Quiet })]),
                ["next"] = "Choose the entry of the product itself: call ipt_exe_uninstall again with uninstall = its name."
            };
        };

        JsonObject Use(UninstallSuggestion entry)
        {
            var silent = entry.Quiet;
            // NSIS does not register its silent switch, but it is always the same.
            if (!silent && entry.Mode == ExeUninstallMode.OtherExe && Technology(exe.ExePath) == "nullsoft")
                (entry, silent) = (entry with { Arguments = $"{entry.Arguments} /S".Trim(), Quiet = true }, true);
            entry.ApplyTo(exe);
            var result = new JsonObject
            {
                ["state"] = "done", ["saved"] = true, ["entry"] = Label(entry.Entry.Name), ["entryVersion"] = Label(entry.Entry.Version), ["silent"] = silent, ["detection"] = "uninstall entry in the registry"
            };
            if (!silent) result["notes"] = new JsonArray("No silent uninstall is registered. If the test waits for input, give the silent command with uninstall.");
            return Keep(result);
        }

        JsonObject Keep(JsonObject result)
        {
            if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) != digest) throw new ActionException("The package was changed in the meantime.", "Try again.");
            project.MarkDirty();
            PackageProjectSerializer.Save(project, file);
            result["next"] = "Run ipt_build, then ipt_test.";
            return result;
        }
    }

    private string? Technology(string exe)
    {
        try { return pc.ReadExe(exe).InstallerType; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    /// <summary>A name that an installer registered: shortened and without control characters.</summary>
    private static string Label(string text) => new([.. (text.Length > 96 ? text[..96] : text).Select(c => char.IsControl(c) ? ' ' : c)]);

    private string? OldName(string path)
    {
        try { return File.Exists(path) ? pc.ReadMsi(path).Name : null; }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    // ---- Check ------------------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, string> Fixes = new()
    {
        ["name"] = "Enter a package name.", ["version"] = "Enter a package version.", ["customer"] = "Choose a customer. Optional.",
        ["apps"] = "Add an app.", ["duplicateAppName"] = "Give each app its own name.", ["unassignedAction"] = "Move the action to an existing app.",
        ["actions"] = "Add an action to this app, or remove the app.", ["msiPath"] = "Choose the MSI.", ["productCode"] = "Choose the MSI again, so that its ProductCode is read.",
        ["exePath"] = "Choose the EXE.", ["uninstallMode"] = "Run ipt_exe_uninstall: it finds out how the EXE is uninstalled.",
        ["installOrUninstall"] = "Enter the PowerShell code.", ["settings"] = "Open this action in IntunePrepTool: it shows what is missing.",
        ["file"] = "A source file is missing. Choose it again.", ["outsideFolder"] = "Its files are outside the package folder. Use Create package directory for this action in IntunePrepTool.",
        ["contentPrepTool"] = "Install the Win32 Content Prep Tool on the Prerequisites page.", ["windowsSandbox"] = "Install Windows Sandbox on the Prerequisites page. Only needed for ipt_test."
    };

    public JsonObject Validate(string path)
    {
        var (project, _) = Load(path);
        var issues = Issues(project);
        var blocking = issues.Any(i => i.Field is not ("customer" or "windowsSandbox"));
        return new JsonObject
        {
            ["schema"] = 1, ["ready"] = !blocking,
            ["issues"] = new JsonArray([.. issues.Take(MaxIssues).Select(i => (JsonNode)new JsonObject { ["at"] = i.At, ["field"] = i.Field, ["fix"] = Fixes[i.Field] })]),
            ["builds"] = new JsonArray([.. project.GetWin32Apps().Take(12).Select(a => (JsonNode)new JsonObject { ["app"] = a.Key, ["state"] = BuildState(project, a) })]),
            ["truncated"] = issues.Count > MaxIssues || project.Apps.Count > 12
        };
    }

    private List<(string At, string Field)> Issues(PackageProject project)
    {
        var issues = new List<(string, string)>();
        foreach (var issue in PackageSummary.Create(project, project.Version, int.MaxValue).GetProperty("issues").EnumerateArray().Select(i => i.GetString()!))
        {
            var dot = issue.LastIndexOf('.');
            issues.Add(dot < 0 ? ("package", issue) : (issue[..dot], issue[(dot + 1)..]));
        }
        var generator = new ScriptGenerator();
        foreach (var app in project.GetWin32Apps())
        {
            if (project.SourceFolderFor(app.Target) is { } folder && !Allowed(project, folder)) issues.Add((app.Key, "outsideFolder"));
            else if (project.SourceFolderFor(app.Target) is { } source && !Directory.Exists(source)) issues.Add((app.Key, "file"));
            for (var i = 0; i < app.Components.Count; i++)
            {
                var at = $"{app.Key}.{i + 1}.{app.Components[i].Kind}";
                var files = Files(generator, app.Components[i]).ToList();
                if (files.Any(f => !Allowed(project, f))) issues.Add((at, "outsideFolder"));
                else if (files.Any(f => !File.Exists(f))) issues.Add((at, "file"));
            }
        }
        if (pc.Builder() is null) issues.Add(("pc", "contentPrepTool"));
        if (!pc.SandboxAvailable()) issues.Add(("pc", "windowsSandbox"));
        return issues;
    }

    private static IEnumerable<string> Files(ScriptGenerator generator, PackageComponent component)
    {
        IEnumerable<string?> files;
        try { files = [.. generator.InputFiles(component)]; }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException) { files = []; } // an incomplete action has its own issue
        if (component is PowerShellScriptComponent script) files = files.Append(script.InstallScriptPath).Append(script.UninstallScriptPath);
        return files.Where(f => !string.IsNullOrWhiteSpace(f)).Cast<string>();
    }

    /// <summary>
    /// A package file can name any path on this PC. Only files in the package folder or in the Downloads folder of the
    /// customer go into a build that an AI client starts.
    /// </summary>
    private bool Allowed(PackageProject project, string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var folders = new List<string> { Root };
        if (project.CustomerName is { } name && pc.Customers.Find(name)?.DownloadFolder is { Length: > 0 } downloads && Path.IsPathFullyQualified(downloads)) folders.Add(downloads);
        if (!folders.Any(f => PackageFolder.Contains(f, path))) return false;
        var folder = new DirectoryInfo(Directory.Exists(path) ? path : Path.GetDirectoryName(Path.GetFullPath(path))!);
        return !folder.Exists || PackageFolder.Accessible(folder);
    }

    private void CheckInputs(PackageProject project)
    {
        if (Issues(project).FirstOrDefault(i => i.Field is "outsideFolder" or "file") is { Field: not null } issue)
            throw new ActionException($"{issue.At}: {Fixes[issue.Field]}", "Run ipt_validate for all issues.");
    }

    private static string DetectionOf(string archive) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(archive)!, "..", "source", "detection.ps1"));

    /// <summary>none, current or outdated: whether the last build still matches the package and its files.</summary>
    private static string BuildState(PackageProject project, Win32AppDefinition app, CancellationToken token = default)
    {
        if (project.FindApp(app.Target) is not { LastIntuneWin: { } file, LastBuildFingerprint: { } fingerprint }) return "none";
        try { return BuildFingerprint.Complete(BuildFingerprint.Inputs(project, app, token), file, DetectionOf(file), token) == fingerprint ? "current" : "outdated"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return "outdated"; }
    }

    // ---- Build and test ---------------------------------------------------------------------------------------------

    private static IReadOnlyList<Win32AppDefinition> Choose(PackageProject project, string? app)
    {
        var apps = project.GetWin32Apps();
        if (string.IsNullOrWhiteSpace(app)) return apps;
        return apps.Where(a => a.Key.Equals(app, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } one ? one
            : throw new ActionException("This package does not have that app.", "Use one of: " + string.Join(", ", apps.Take(12).Select(a => a.Key)) + ".", "app");
    }

    /// <summary>Checks everything that can be checked now, so that only the work itself becomes a job.</summary>
    public Func<JobList.Job, Task<JsonObject>> Build(string path, string? app)
    {
        var (project, digest) = Load(path);
        var apps = Choose(project, app);
        if (pc.Builder() is not { } builder) throw new ActionException("The Win32 Content Prep Tool is not installed.", Fixes["contentPrepTool"]);
        var problems = Issues(project).Where(i => i.Field is not ("customer" or "windowsSandbox")).ToList();
        if (problems.Count > 0) throw new ActionException($"{problems[0].At}: {Fixes[problems[0].Field]}", "Run ipt_validate for all issues.");
        foreach (var chosen in apps) PackageBuild.Validate(project, chosen, installTest: false);
        return async job =>
        {
            var root = PackageBuild.NewFolder(project);
            var generator = PackageBuild.Generator(project, pc.Customers);
            var builds = new List<BuiltApp>();
            foreach (var chosen in apps)
            {
                job.Stage = $"building {chosen.Key}";
                builds.Add(await PackageBuild.BuildAsync(project, chosen, root, generator, builder, null, job.Stop.Token).ConfigureAwait(false));
            }
            // Someone can have saved the package in the editor in the meantime.
            if (Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(project.FilePath!, job.Stop.Token).ConfigureAwait(false))) != digest)
                throw new ActionException("The package was changed during the build.", "Build again.");
            PackageBuild.Record(project, builds);
            PackageProjectSerializer.Save(project, project.FilePath!);
            return new JsonObject
            {
                ["state"] = "done", ["version"] = project.Version,
                ["builds"] = new JsonArray([.. builds.Select(b => (JsonNode)new JsonObject
                {
                    ["app"] = b.App.Key, ["file"] = Relative(b.File), ["bytes"] = new FileInfo(b.File).Length
                })]),
                ["next"] = "Run ipt_test."
            };
        };
    }

    private sealed record TestTarget(Win32AppDefinition App, PackageApp Entry, string Folder, string Source, string Snapshot);

    /// <summary>Tests the last build of each app in its own new Windows Sandbox. Never on this PC.</summary>
    public Func<JobList.Job, Task<JsonObject>> Test(string path, string? app)
    {
        var (project, digest) = Load(path);
        var apps = Choose(project, app);
        if (!pc.SandboxAvailable()) throw new ActionException("Windows Sandbox is not installed. Nothing was tested.", "Install it on the Prerequisites page of IntunePrepTool. Packages are never tested on this PC itself.");
        foreach (var chosen in apps)
            if (BuildState(project, chosen) is var state and not "current")
                throw new ActionException(state == "none" ? $"{chosen.Key} has no build." : $"{chosen.Key} changed after the last build.", "Run ipt_build first.");
        return async job =>
        {
            var token = job.Stop.Token;
            var leases = new List<FileStream>();
            var pending = new List<(TestTarget Target, DateTime Started, SandboxOutcome Outcome, JsonObject Result)>();
            try
            {
                // Snapshot all selected folders before the first guest starts. Keep each lease until
                // the whole batch is checked: files of app 1 can change while app 2 is being tested.
                var targets = new List<TestTarget>();
                foreach (var chosen in apps)
                {
                    var entry = project.FindApp(chosen.Target)!;
                    leases.Add(BuildTest.Begin(entry.LastIntuneWin!));
                    var folder = BuildTest.FolderOf(entry.LastIntuneWin!);
                    var source = Path.Combine(folder, "source");
                    targets.Add(new(chosen, entry, folder, source, Snapshot(source)));
                }
                foreach (var target in targets)
                {
                    var chosen = target.App;
                    job.Stage = $"testing {chosen.Key} in Windows Sandbox";
                    var log = Path.Combine(target.Folder, "test-log.txt");
                    var started = DateTime.UtcNow;
                    SandboxOutcome outcome;
                    await using (var writer = new StreamWriter(log, append: false) { AutoFlush = true })
                        outcome = await pc.Test(new SandboxApp(chosen.DisplayName, chosen.Context, target.Source), new LogWriter(writer), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var result = new JsonObject
                    {
                        ["app"] = chosen.Key, ["passed"] = outcome.Result.Success, ["result"] = outcome.Result.Text,
                        ["steps"] = new JsonArray([.. outcome.Steps.Select(s => (JsonNode)new JsonObject { ["step"] = s.Name, ["exitCode"] = s.ExitCode, ["seconds"] = s.Seconds })])
                    };
                    if (outcome.Restart) result["restart"] = true;
                    if (!outcome.Result.Success) result["log"] = Relative(log);
                    pending.Add((target, started, outcome, result));
                    if (!outcome.Result.Success) break;
                }

                job.Stage = "checking the tested builds";
                foreach (var target in targets)
                    if (Snapshot(target.Source) != target.Snapshot || BuildState(project, target.App, token) != "current")
                        throw Changed();
                if (packages.Load(path).Digest != digest) throw Changed();
                token.ThrowIfCancellationRequested();
                foreach (var (target, started, outcome, result) in pending)
                {
                    await BuildTest.SaveAsync(target.Entry.LastIntuneWin!, target.Entry.LastBuildFingerprint,
                        outcome.Result.Success, started, result["steps"]!.DeepClone(), outcome.Restart).ConfigureAwait(false);
                }
                var passed = pending.All(p => p.Outcome.Result.Success);
                return new JsonObject
                {
                    ["state"] = "done", ["passed"] = passed, ["version"] = project.Version,
                    ["tests"] = new JsonArray([.. pending.Select(p => (JsonNode)p.Result)]),
                    ["next"] = passed ? "The build is ready for an upload." : "Fix the package and build it again before an upload. The log can contain output of the installer."
                };
            }
            finally
            {
                foreach (var lease in leases) lease.Dispose();
            }

            string Snapshot(string source)
            {
                try { return BuildFingerprint.TestSource(source, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Changed(); }
            }

            static ActionException Changed() => new("The package, its sources or a build changed or became unavailable during the test. No test result was saved.",
                "Check the files, then run ipt_build and ipt_test again.");
        };
    }

    // ---- Capture ----------------------------------------------------------------------------------------------------

    /// <summary>The last capture of each package file: the steps of the user go there.</summary>
    private readonly Dictionary<string, (JobList.Job Job, CaptureLink Link)> _captures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Installs the package in a new Windows Sandbox, where the user sets up the app. The chosen changes go into the package.
    /// The answers hold numbers only: names, paths and values of captured settings stay on this PC.
    /// </summary>
    public Func<JobList.Job, Task<JsonObject>> Capture(string path, string? app, bool separate = false)
    {
        var (project, digest) = Load(path);
        var apps = Choose(project, app);
        if (apps.Count == 0) throw new ActionException("This package has no app.", null, "path");
        CheckInputs(project);
        if (!pc.SandboxAvailable()) throw new ActionException("Windows Sandbox is not installed.", "Install it on the Prerequisites page of IntunePrepTool.");
        if (pc.Capture is not { } capture) throw new ActionException("This server cannot open a window.", "Connect the client again under Settings, AI: skills & MCP in IntunePrepTool.");
        try { foreach (var chosen in apps) PackageBuild.Validate(project, chosen, installTest: true); }
        catch (InvalidOperationException) { throw new ActionException("This package is not complete.", "Run ipt_validate."); }
        var file = project.FilePath!;
        return async job =>
        {
            const string preparing = "starting Windows Sandbox and installing the package there";
            var link = new CaptureLink(state =>
            {
                switch (state.Name)
                {
                    case CaptureState.Setup:
                        job.AskUser("the user sets up the app in Windows Sandbox",
                            "Tell the user now: the app is ready in Windows Sandbox. Open it there, make the changes, close the app but leave the Sandbox open, and say here when that is done. Then end your turn and wait for the user; do not poll. After that call ipt_capture with step show.");
                        break;
                    case CaptureState.Review when state.Proposed > 0:
                        job.AskUser($"{state.Proposed} changes are proposed in the list in Windows Sandbox",
                            "Tell the user: check the list in the Sandbox and click Add to package there, or say here that the proposal is fine. Then end your turn and wait. After a yes call ipt_capture with step add; if the user clicked it, call ipt_status; after more changes in the app, step show again.");
                        break;
                    case CaptureState.Review:
                        job.AskUser("no changes were found",
                            "Tell the user: many apps save their settings only when they are closed. Close the app in the Sandbox and say here when that is done. Wait for the user, then call ipt_capture with step show again.");
                        break;
                    case CaptureState.Problem:
                        job.AskUser("the capture window shows a problem", "Ask the user to read and close the message in the window. Then call ipt_status.");
                        break;
                    case CaptureState.Compare: job.Working("looking for the changes"); break;
                    default: job.Working(preparing); break;
                }
            });
            job.Working(preparing);
            lock (_captures) _captures[file] = (job, link);
            CaptureOutcome outcome;
            try { outcome = await capture(new(file, digest, [.. apps.Select(a => a.Key)], separate ? Root : null), link, job.Stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new JsonObject { ["state"] = "cancelled", ["next"] = "The Sandbox can still be open. The user can finish there with its own buttons, or close it." };
            }
            catch (Exception ex) when (ex is IOException or JsonException or Win32Exception)
            {
                return new JsonObject { ["state"] = "failed", ["error"] = "The outcome of the capture is unknown.", ["next"] = "Run ipt_inspect to see whether the changes are in the package." };
            }
            var result = new JsonObject { ["state"] = outcome.State == CaptureOutcome.Failed ? "failed" : "done", ["outcome"] = outcome.State };
            if (outcome.Apps is { Count: > 0 } added)
                result["added"] = new JsonArray([.. added.Select(a => (JsonNode)new JsonObject { ["app"] = a.Key, ["registry"] = a.Registry, ["files"] = a.Files, ["newApp"] = a.IsNew })]);
            if (outcome.Reason is CaptureProblem.SandboxClosed or CaptureProblem.Starting or CaptureProblem.Reading or CaptureProblem.Saving or CaptureProblem.Other) result["reason"] = outcome.Reason;
            var own = outcome.Package is { } created && PackageFolder.Contains(Root, created) ? Relative(created) : null;
            if (own is not null) result["path"] = own;
            result["next"] = outcome.State switch
            {
                CaptureOutcome.Added when separate => "The changes are saved in this settings package; the first package did not change. Tell the user the numbers, and that the app itself is not in it: both have to be assigned in Intune. Then ipt_build and ipt_test with this path.",
                CaptureOutcome.Added => "The changes are saved in the package. Tell the user the numbers, and that IntunePrepTool shows the details." +
                    (outcome.Apps?.FirstOrDefault(a => a.IsNew) is { } extra ? $" The package now also has a {extra.Key} app, because {(extra.Key.StartsWith("User", StringComparison.Ordinal) ? "settings of the user" : "settings of the computer")} need their own app: say so, it has to be uploaded and assigned too." : "") +
                    " Then ipt_build and ipt_test.",
                CaptureOutcome.Changed => "The package was changed in the meantime. Start the capture again.",
                CaptureOutcome.AlreadyOpen => "A capture of this package is open already. The user can finish it in the Sandbox.",
                CaptureOutcome.Failed => outcome.Reason switch
                {
                    CaptureProblem.SandboxClosed => "Windows Sandbox was closed, or stopped answering, before the changes were saved. The package did not change. Tell the user to close only the app next time, not the Sandbox, and ask whether to start again.",
                    CaptureProblem.Starting => "The capture could not start. The package did not change. Another open Windows Sandbox is a common cause. Ask the user before you try again.",
                    CaptureProblem.Saving => "The changes were chosen but could not be saved in the package. Check that no other program uses the package folder, and ask the user before you try again.",
                    _ => "The window showed the message. The package did not change. Ask the user before you try again."
                },
                _ => "The user stopped, or added nothing. The package did not change. Ask before you try again."
            };
            return result;
        };
    }

    /// <summary>Passes on what the user said in the chat. Returns the job, and what to do before waiting for it.</summary>
    public (int Job, Action Send) CaptureStepOf(string path, string step)
    {
        var (project, _) = Load(path);
        (JobList.Job Job, CaptureLink Link) running;
        lock (_captures)
            if (!_captures.TryGetValue(project.FilePath!, out running))
                throw new ActionException("There is no capture of this package.", "Start it with ipt_capture without step. If the Sandbox is still open, the user can finish there with its own buttons.", "step");
        if (!running.Job.Work.IsCompleted)
        {
            var state = running.Link.State;
            if (step == CaptureStep.Show && state?.Name is not (CaptureState.Setup or CaptureState.Review))
                throw new ActionException("The app is not ready for that yet.", "Call ipt_status and follow its next.", "step");
            if (step == CaptureStep.Add && state is not { Name: CaptureState.Review, Proposed: > 0 })
                throw new ActionException("There are no proposed changes now.", "Call ipt_capture with step show first.", "step");
        }
        return (running.Job.Id, () => running.Link.Send(step));
    }

    // ---- Documentation ----------------------------------------------------------------------------------------------

    /// <summary>The same document as Create documentation in the editor. The answer never holds text of the template.</summary>
    public JsonObject Document(string path, bool standard)
    {
        var (project, _) = Load(path);
        var chosen = standard ? null : pc.DocumentTemplate();
        byte[] template;
        try
        {
            template = chosen is null ? WordTemplate.Default() : WordTemplate.Read(chosen);
            WordTemplate.Check(template); // throws when it is no Word file
        }
        catch (Exception ex) when (chosen is not null && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ActionException("The template of the user could not be used.",
                "Tell the user: check it under Settings, Templates in IntunePrepTool and close it in Word. Only use standard when the user agrees.", "standard");
        }
        var created = PackageDocumentation.Create(project, template, Environment.UserName);
        var result = new JsonObject { ["schema"] = 1, ["file"] = Relative(created.File), ["template"] = chosen is null ? "standard" : "own" };
        if (created.Problems.Count > 0)
            result["notes"] = new JsonArray($"The template has {created.Problems.Count} problem(s), for example a misspelled field. Settings, Templates in IntunePrepTool shows them.");
        var apps = project.GetWin32Apps();
        if (apps.Any(a => project.FindApp(a.Target)?.LastIntuneWin is null)) result["next"] = "Not every app has a build yet. Make the document again after the build or upload to include that.";
        return result;
    }

    // ---- Upload -----------------------------------------------------------------------------------------------------

    /// <summary>One app of the upload. Blocker is set when it cannot be uploaded now.</summary>
    private sealed record Planned(Win32AppDefinition App, string? ExistingId, long Bytes, string Test, string? Blocker, string? Fix);

    private sealed record UploadPlan(PackageProject Project, string Digest, Tenant Tenant, bool Update, IReadOnlyList<Planned> Apps);

    private Tenant TenantOf(PackageProject project, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            name = (project.CustomerName is { } customer ? pc.Customers.Find(customer)?.DefaultTenantName : null) ??
                throw new ActionException("Choose the tenant.", "Ask the user for the tenant name.", "tenant");
        return pc.Tenants.Find(name.Trim()) ?? throw new ActionException("Unknown tenant.", "Use the exact name from Settings, Tenants in IntunePrepTool.", "tenant");
    }

    private UploadPlan Prepare(string path, string? tenantName, string? app, bool update)
    {
        var (project, digest) = Load(path);
        var tenant = TenantOf(project, tenantName);
        return new(project, digest, tenant, update, [.. Choose(project, app).Select(chosen =>
        {
            var entry = project.FindApp(chosen.Target)!;
            var existing = entry.IntuneAppIds.GetValueOrDefault(tenant.Name);
            var build = BuildState(project, chosen);
            var test = build != "current" ? "none" : BuildTest.Find(entry.LastIntuneWin, entry.LastBuildFingerprint) is { } result ? result.Passed ? "passed" : "failed" : "none";
            var (blocker, fix) = (build, test) switch
            {
                ("none", _) => ("There is no build.", "Run ipt_build and ipt_test."),
                ("outdated", _) => ("The package changed after the last build.", "Run ipt_build and ipt_test."),
                (_, "failed") => ("The test of this build failed.", "Fix the package, then run ipt_build and ipt_test."),
                (_, "none") => ("This build was not tested.", "Run ipt_test."),
                _ when entry.IsUploaded(tenant.Name) => ("This build is in the tenant already.", "Nothing to upload."),
                _ when update && existing is null => ("This package did not upload an earlier version to this tenant.", "Leave out update, or use IntunePrepTool."),
                _ => ((string?)null, (string?)null)
            };
            return new Planned(chosen, existing, build == "none" || !File.Exists(entry.LastIntuneWin) ? 0 : new FileInfo(entry.LastIntuneWin!).Length, test, blocker, fix);
        })]);
    }

    /// <summary>What the client gives per target: names, never IDs.</summary>
    internal sealed record TargetInput(string? Target, string? Group, string? Intent, string? Filter, string? FilterMode);

    private static AssignmentChange Change(TargetInput input, bool remove)
    {
        var field = remove ? "remove" : "set";
        var (kind, exclude) = input.Target?.Trim().ToLowerInvariant() switch
        {
            "all_devices" => (AssignmentTargetKind.AllDevices, false),
            "all_users" => (AssignmentTargetKind.AllUsers, false),
            "device_group" => (AssignmentTargetKind.DeviceGroup, false),
            "user_group" => (AssignmentTargetKind.UserGroup, false),
            "exclude_group" => (AssignmentTargetKind.DeviceGroup, true),
            _ => throw new ActionException("Unknown target.", "Use all_devices, all_users, device_group, user_group or exclude_group.", field)
        };
        var grouped = kind is AssignmentTargetKind.DeviceGroup or AssignmentTargetKind.UserGroup;
        if (grouped == string.IsNullOrWhiteSpace(input.Group)) throw new ActionException(grouped ? "Give the exact name of the group." : "Only a group target takes a group.", null, field);
        if (remove)
            return input.Intent is null && input.Filter is null && input.FilterMode is null ? new(true, kind, exclude, input.Group?.Trim(), AssignmentIntent.Required)
                : throw new ActionException("To remove a target, give only target and group.", null, field);
        var intent = input.Intent?.Trim().ToLowerInvariant() switch
        {
            "required" => AssignmentIntent.Required, "available" => AssignmentIntent.Available, "uninstall" => AssignmentIntent.Uninstall,
            _ => throw new ActionException("Give the intent.", "Use required, available or uninstall.", field)
        };
        if (input.Filter is { Length: > 0 } && (exclude || kind is AssignmentTargetKind.AllUsers or AssignmentTargetKind.UserGroup))
            throw new ActionException("A device filter fits only all_devices and device_group.", null, field);
        var mode = input.FilterMode?.Trim().ToLowerInvariant() switch
        {
            null or "" or "include" => AssignmentFilterMode.Include, "exclude" => AssignmentFilterMode.Exclude,
            _ => throw new ActionException("Unknown filter mode.", "Use include or exclude.", field)
        };
        return new(false, kind, exclude, input.Group?.Trim(), intent, input.Filter?.Trim(), mode);
    }

    /// <summary>Asks the user to approve other assignments for an app that this package uploaded before.</summary>
    public Func<JobList.Job, Task<JsonObject>> ChangeAssignments(string path, string? tenantName, string? app, IReadOnlyList<TargetInput> set, IReadOnlyList<TargetInput> remove)
    {
        var (project, _) = Load(path);
        var tenant = TenantOf(project, tenantName);
        var apps = Choose(project, app);
        if (apps.Count > 1) throw new ActionException("This package has several apps.", "Choose one with app: " + string.Join(", ", apps.Take(12).Select(a => a.Key)) + ".", "app");
        var chosen = apps.Count == 1 ? apps[0] : throw new ActionException("This package has no app.", null, "path");
        if (project.FindApp(chosen.Target)?.IntuneAppIds.GetValueOrDefault(tenant.Name) is not { Length: > 0 } id)
            throw new ActionException("This package did not upload this app to this tenant.", "Upload it first, or change the assignments in IntunePrepTool under Upload.", "tenant");
        var changes = set.Select(s => Change(s, false)).Concat(remove.Select(r => Change(r, true))).ToList();
        if (changes.Count == 0) throw new ActionException("Nothing to change.", "Give set, remove or both.", "set", "remove");
        if (changes.Select(c => (c.Target is AssignmentTargetKind.UserGroup ? AssignmentTargetKind.DeviceGroup : c.Target, c.Group?.ToUpperInvariant())).Distinct().Count() != changes.Count)
            throw new ActionException("A target is given twice.", "Give each target once.", "set", "remove");
        if (pc.AskAssignments is not { } ask) throw new ActionException("This server cannot open a window.", "Connect the client again under Settings, AI: skills & MCP in IntunePrepTool.");
        var request = new AssignmentRequest(tenant.Name, id, chosen.DisplayName, changes);
        return async job =>
        {
            job.Stage = "waiting for the user in the assignments window of IntunePrepTool";
            AssignmentOutcome outcome;
            try { outcome = await ask(request, job.Stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new JsonObject { ["state"] = "cancelled", ["next"] = "The window can still be open. Only the user decides there; do not ask again without checking." };
            }
            catch (Exception ex) when (ex is IOException or JsonException or Win32Exception)
            {
                return new JsonObject { ["state"] = "failed", ["error"] = "The outcome of the window is unknown.", ["next"] = "Ask the user, or check the assignments in Intune before you try again." };
            }
            var result = new JsonObject { ["state"] = "done", ["outcome"] = outcome.State, ["tenant"] = tenant.Name, ["app"] = chosen.Key };
            if (outcome.Edited) result["editedByUser"] = true;
            if (outcome.Changes is { } saved) result["changes"] = new JsonArray([.. saved.Take(40).Select(l => (JsonNode)l)]);
            result["next"] = outcome.State switch
            {
                AssignmentOutcome.Saved => outcome.Edited ? "Saved, but the user changed the proposal first. Ask what it is now if you need it." : "Saved and confirmed in Intune.",
                AssignmentOutcome.Unconfirmed => "Not everything is confirmed. The user should check the assignments in Intune.",
                AssignmentOutcome.Same => "Intune has these assignments already.",
                AssignmentOutcome.AlreadyOpen => "The user already has a window for this app. Wait for the user.",
                _ => "The user did not save it. Ask before you try again."
            };
            return result;
        };
    }

    /// <summary>What an upload would do, from the package alone. No sign-in, nothing is sent.</summary>
    public JsonObject PlanUpload(string path, string? tenant, string? app, bool update)
    {
        var plan = Prepare(path, tenant, app, update);
        var ready = plan.Apps.All(a => a.Blocker is null);
        var notes = new JsonArray();
        if (plan.Apps.Any(a => a.App.Components.Any(c => c is PowerShellScriptComponent or ScheduledTaskComponent))) notes.Add("This upload contains script code. The user should read it in IntunePrepTool first.");
        if (update) notes.Add("The new content goes to everyone who has the app assigned. Name, texts, logo, assignments and supersedence stay.");
        else
        {
            notes.Add("New apps start without assignments. The user can add them in the upload window.");
            if (plan.Apps.Any(a => a.ExistingId is not null)) notes.Add("An earlier version is in this tenant. The window suggests to supersede it; use update to replace its content instead.");
        }
        return new JsonObject
        {
            ["schema"] = 1, ["ready"] = ready, ["tenant"] = plan.Tenant.Name, ["name"] = plan.Project.Name, ["version"] = plan.Project.Version,
            ["apps"] = new JsonArray([.. plan.Apps.Take(12).Select(a =>
            {
                var data = new JsonObject
                {
                    ["app"] = a.App.Key, ["operation"] = update ? "update" : "new", ["bytes"] = a.Bytes, ["test"] = a.Test
                };
                if (a.ExistingId is not null) data["existingId"] = a.ExistingId;
                if (a.Blocker is not null) (data["blocked"], data["fix"]) = (a.Blocker, a.Fix);
                return (JsonNode)data;
            })]),
            ["notes"] = notes,
            ["next"] = ready ? "Show this to the user. ipt_publish opens the upload window; the user approves there." : "Solve what is blocked first."
        };
    }

    /// <summary>Asks the user to approve the upload in IntunePrepTool and waits for the outcome.</summary>
    public Func<JobList.Job, Task<JsonObject>> Publish(string path, string? tenant, string? app, bool update)
    {
        var plan = Prepare(path, tenant, app, update);
        if (plan.Apps.FirstOrDefault(a => a.Blocker is not null) is { } blocked)
            throw new ActionException($"{blocked.App.Key}: {blocked.Blocker}", blocked.Fix);
        if (pc.AskUser is not { } ask) throw new ActionException("This server cannot open the upload window.", "Connect the client again under Settings, AI: skills & MCP in IntunePrepTool.");
        var request = new ApprovalRequest(plan.Project.FilePath!, plan.Digest, plan.Tenant.Name, [.. plan.Apps.Select(a => a.App.Key)], update);
        return async job =>
        {
            job.Stage = "waiting for the user in the upload window of IntunePrepTool";
            ApprovalOutcome outcome;
            try { outcome = await ask(request, job.Stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new JsonObject { ["state"] = "cancelled", ["next"] = "The upload window can still be open. Only the user decides there; do not ask again without checking." };
            }
            catch (Exception ex) when (ex is IOException or JsonException or Win32Exception)
            {
                return new JsonObject { ["state"] = "failed", ["error"] = "The outcome of the upload window is unknown.", ["next"] = "Ask the user, or check the app in Intune before you try again." };
            }
            var result = new JsonObject
            {
                ["state"] = "done", ["outcome"] = outcome.State, ["tenant"] = plan.Tenant.Name, ["version"] = plan.Project.Version,
                ["apps"] = new JsonArray([.. (outcome.Apps ?? []).Select(a =>
                {
                    var data = new JsonObject { ["app"] = a.Key, ["id"] = a.Id, ["operation"] = a.Updated ? "update" : "new" };
                    if (a.Relationships is { } relationships) data["relationshipsConfirmed"] = relationships;
                    if (a.Assignments is { } assignments) data["assignmentsConfirmed"] = assignments;
                    return (JsonNode)data;
                })])
            };
            result["next"] = outcome.State switch
            {
                ApprovalOutcome.Uploaded => "Done.",
                ApprovalOutcome.Incomplete => "Tell the user what is missing. The details are in the upload window and in Intune.",
                ApprovalOutcome.Changed => "The package changed. Run ipt_plan_upload again.",
                ApprovalOutcome.AlreadyOpen => "The user already has an upload window for this package. Wait for the user.",
                _ => "The user did not upload it. Ask before you try again."
            };
            return result;
        };
    }

    private sealed class LogWriter(StreamWriter writer) : IProgress<string>
    {
        public void Report(string value) { lock (writer) try { writer.WriteLine(value); } catch (ObjectDisposedException) { } }
    }
}
