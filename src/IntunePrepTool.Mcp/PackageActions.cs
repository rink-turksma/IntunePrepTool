using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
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
    ITenantRepository Tenants,
    Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>>? AskUser)
{
    public static ActionServices ForThisPc() => new(new JsonCustomerRepository(), MsiMetadata.Read,
        () => IntuneWinBuilder.FindTool(AppPaths.ToolsFolder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IntunePrepTool"))
            is { } tool ? new IntuneWinBuilder(tool) : null,
        () => WindowsSandboxPrerequisite.IsAvailable, TestInSandboxAsync, new JsonTenantRepository(),
        // The small server for tests has no windows.
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name == "IntunePrepTool" && Environment.ProcessPath is { } exe
            ? (request, ct) => AskUserAsync(exe, request, ct) : null);

    /// <summary>
    /// Opens the upload window in a process of its own, so it does not end with the AI client. The answer comes back in a file.
    /// Nothing in the request can press the button.
    /// </summary>
    private static async Task<ApprovalOutcome> AskUserAsync(string exe, ApprovalRequest request, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("IntunePrepTool-upload-").FullName;
        var file = Path.Combine(folder, "request.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(request), ct).ConfigureAwait(false);
        using var window = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
        {
            UseShellExecute = true, ArgumentList = { ApprovalRequest.Option, file }
        }) ?? throw new IOException("The upload window did not start.");
        await window.WaitForExitAsync(ct).ConfigureAwait(false); // cancelled: the window stays, the user decides there
        try
        {
            return JsonSerializer.Deserialize<ApprovalOutcome>(await File.ReadAllTextAsync(Path.Combine(folder, ApprovalRequest.ResultFile), ct).ConfigureAwait(false))!;
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<SandboxOutcome> TestInSandboxAsync(SandboxApp app, IProgress<string> output, CancellationToken ct)
    {
        await SandboxSession.Closing.WaitAsync(ct).ConfigureAwait(false);
        using var session = SandboxSession.Create(new SandboxOptions { Apps = [app], Network = AppSettings.Load().SandboxNetwork }, ct: ct, progress: output);
        await session.StartAsync(ct).ConfigureAwait(false);
        var test = new SandboxTest(session.Channel);
        var result = await test.InstallAsync(output, ct).ConfigureAwait(false);
        if (result.Success) result = await test.UninstallAsync(output, ct).ConfigureAwait(false);
        return new(result, test.Steps, test.RestartNeeded);
    }
}

/// <summary>
/// Create, update, check, build and test packages below one folder. Answers hold our own short texts, names and relative
/// paths: never script text, arguments or messages that can contain them. Nothing is installed on this PC.
/// </summary>
internal sealed class PackageActions(PackageInspector packages, ActionServices pc)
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

    /// <summary>An MSI below the package folder, or else in the Downloads folder of the customer.</summary>
    private (string Path, MsiMetadata Data) Msi(string relative, Customer? customer)
    {
        var file = PackageFolder.Find(Root, relative, ".msi");
        if (file is null && customer?.DownloadFolder is { Length: > 0 } downloads && Path.IsPathFullyQualified(downloads))
            file = PackageFolder.Find(downloads, relative, ".msi");
        if (file is null)
            throw new ActionException("The MSI was not found.", "Use a relative path to an .msi in the package folder or in the Downloads folder of the customer.", "msi");
        MsiMetadata data;
        try { data = pc.ReadMsi(file.FullName); }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException) { throw new ActionException("Windows Installer cannot read this MSI.", "Check the file.", "msi"); }
        if (!Guid.TryParse(data.Code, out var code) || code == Guid.Empty) throw new ActionException("The MSI has no valid ProductCode.", "Check the file.", "msi");
        return (file.FullName, data);
    }

    public JsonObject CreateMsi(string msi, string? customerName, string? app, string? name, string? version)
    {
        Customer? customer = null;
        if (!string.IsNullOrWhiteSpace(customerName))
            customer = pc.Customers.Find(customerName.Trim()) ??
                throw new ActionException("Unknown customer.", "Use the exact name from Settings, Customers in IntunePrepTool.", "customer");
        else if (pc.Customers.GetAll().Count > 0) throw new ActionException("Choose the customer.", "Ask the user for the customer name.", "customer");
        var target = PackageProject.DefaultVariant;
        if (!string.IsNullOrWhiteSpace(app) && (!AppTarget.TryParse(app, out target) || !PackageProject.AllVariants.Contains(target)))
            throw new ActionException("Unknown app type.", "Use System-x86, System-x64, User-x86 or User-x64.", "app");
        var (path, data) = Msi(msi, customer);
        if (string.IsNullOrWhiteSpace(name ?? data.Name)) throw new ActionException("The MSI has no product name.", "Ask the user for a package name.", "name");
        PackageProject project;
        try { project = PackageCreation.FromMsi(path, data, Root, target, customer?.Name, name, version); }
        catch (InvalidOperationException) { throw new ActionException("The package name and version must form a valid folder name.", "Give another name or version.", "name", "version"); }
        catch (IOException) when (Directory.Exists(Path.Combine(Root, $"{(name ?? data.Name).Trim()} {(version ?? data.Version).Trim()}")))
        {
            throw new ActionException("A package with this name and version already exists.", "Use ipt_update for a new version, or give another name or version.", "name", "version");
        }
        return new JsonObject
        {
            ["schema"] = 1, ["path"] = Relative(project.FilePath!), ["name"] = project.Name, ["version"] = project.Version,
            ["customer"] = project.CustomerName, ["app"] = target.Key, ["next"] = "Run ipt_build."
        };
    }

    public JsonObject Update(string path, string? version, string? msi, string? action)
    {
        var (original, _) = Load(path);
        CheckInputs(original);
        var customer = original.CustomerName is { } customerName ? pc.Customers.Find(customerName) : null;
        MsiReplacement? replacement = null;
        MsiComponent? old = null;
        JsonObject? change = null;
        var notes = new JsonArray();
        if (!string.IsNullOrWhiteSpace(msi))
        {
            var actions = original.GetWin32Apps().SelectMany(a => a.Components.Select((c, i) => (Key: $"{a.Key}.{i + 1}.Msi", Msi: c as MsiComponent)))
                .Where(a => a.Msi is not null).ToList();
            if (actions.Count == 0) throw new ActionException("This package has no MSI action.", "Leave out msi, or replace the installer in IntunePrepTool.", "msi");
            if (string.IsNullOrWhiteSpace(action) && actions.Count > 1)
                throw new ActionException("This package has several MSI actions: " + string.Join(", ", actions.Take(8).Select(a => a.Key)) + ".", "Choose one with action.", "action");
            var chosen = actions.FirstOrDefault(a => string.IsNullOrWhiteSpace(action) || a.Key.Equals(action, StringComparison.OrdinalIgnoreCase));
            old = chosen.Msi ?? throw new ActionException("Unknown MSI action.", "Use one of: " + string.Join(", ", actions.Take(8).Select(a => a.Key)) + ".", "action");
            var (file, data) = Msi(msi, customer);
            replacement = new(old.Id, file, data);
            version = string.IsNullOrWhiteSpace(version) ? data.Version : version;
            change = new JsonObject { ["action"] = chosen.Key, ["from"] = old.ProductVersion, ["to"] = data.Version };
            if (string.Equals(old.ProductCode, data.Code, StringComparison.OrdinalIgnoreCase)) notes.Add("The new MSI has the same ProductCode as the old one.");
            if (OldName(old.MsiPath) is { Length: > 0 } before && !before.Equals(data.Name, StringComparison.OrdinalIgnoreCase))
                notes.Add("The product name in the new MSI differs from the old MSI. Check that it is the right installer.");
            if (!string.IsNullOrWhiteSpace(old.MstPath)) notes.Add("The MST transform was kept. Check that it fits the new MSI.");
            if (!string.IsNullOrWhiteSpace(old.MspPath)) notes.Add("The MSP patch was kept. It was made for the old MSI: check or remove it in IntunePrepTool.");
        }
        if (string.IsNullOrWhiteSpace(version)) throw new ActionException("Give the new version.", null, "version");
        if (version.Trim().Equals(original.Version.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ActionException("The package already has this version.", "Give another version.", "version");

        // Next to the old version, like the editor does.
        var parent = Path.GetDirectoryName(original.FilePath!)!;
        if (Path.GetFileName(parent).Equals(original.FullName, StringComparison.OrdinalIgnoreCase) && !SameFolder(parent, Root)) parent = Path.GetDirectoryName(parent)!;
        PackageProject project;
        try { project = PackageUpdate.Create(original, version, parent, replace: replacement); }
        catch (InvalidOperationException) { throw new ActionException("The new version could not be made.", "Use a version that is valid in a folder name and run ipt_validate on the original.", "version"); }
        catch (IOException) when (Directory.Exists(Path.Combine(parent, $"{original.Name} {version.Trim()}".Trim())))
        {
            throw new ActionException("This version already exists.", "Give another version.", "version");
        }
        var result = new JsonObject
        {
            ["schema"] = 1, ["path"] = Relative(project.FilePath!), ["original"] = Relative(original.FilePath!), ["name"] = project.Name,
            ["from"] = original.Version, ["to"] = project.Version
        };
        if (change is not null) result["msi"] = change;
        if (notes.Count > 0) result["notes"] = notes;
        result["next"] = "Run ipt_build. The original did not change.";
        return result;
    }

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
        ["exePath"] = "Choose the EXE.", ["uninstallMode"] = "Set how the EXE is uninstalled. Test install in IntunePrepTool can suggest it.",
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
    private static string BuildState(PackageProject project, Win32AppDefinition app)
    {
        if (project.FindApp(app.Target) is not { LastIntuneWin: { } file, LastBuildFingerprint: { } fingerprint }) return "none";
        try { return BuildFingerprint.Complete(BuildFingerprint.Inputs(project, app), file, DetectionOf(file)) == fingerprint ? "current" : "outdated"; }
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

    /// <summary>Tests the last build of each app in its own new Windows Sandbox. Never on this PC.</summary>
    public Func<JobList.Job, Task<JsonObject>> Test(string path, string? app)
    {
        var (project, _) = Load(path);
        var apps = Choose(project, app);
        if (!pc.SandboxAvailable()) throw new ActionException("Windows Sandbox is not installed. Nothing was tested.", "Install it on the Prerequisites page of IntunePrepTool. Packages are never tested on this PC itself.");
        foreach (var chosen in apps)
            if (BuildState(project, chosen) is var state and not "current")
                throw new ActionException(state == "none" ? $"{chosen.Key} has no build." : $"{chosen.Key} changed after the last build.", "Run ipt_build first.");
        return async job =>
        {
            var results = new JsonArray();
            var passed = true;
            foreach (var chosen in apps)
            {
                job.Stage = $"testing {chosen.Key} in Windows Sandbox";
                var entry = project.FindApp(chosen.Target)!;
                var folder = BuildTest.FolderOf(entry.LastIntuneWin!);
                var log = Path.Combine(folder, "test-log.txt");
                var started = DateTime.UtcNow;
                SandboxOutcome outcome;
                await using (var writer = new StreamWriter(log, append: false) { AutoFlush = true })
                    outcome = await pc.Test(new SandboxApp(chosen.DisplayName, chosen.Context, Path.Combine(folder, "source")), new LogWriter(writer), job.Stop.Token).ConfigureAwait(false);
                passed &= outcome.Result.Success;
                var result = new JsonObject
                {
                    ["app"] = chosen.Key, ["passed"] = outcome.Result.Success, ["result"] = outcome.Result.Text,
                    ["steps"] = new JsonArray([.. outcome.Steps.Select(s => (JsonNode)new JsonObject { ["step"] = s.Name, ["exitCode"] = s.ExitCode, ["seconds"] = s.Seconds })])
                };
                if (outcome.Restart) result["restart"] = true;
                if (!outcome.Result.Success) result["log"] = Relative(log);
                // The upload can check later that exactly this build passed.
                await BuildTest.SaveAsync(entry.LastIntuneWin!, entry.LastBuildFingerprint, outcome.Result.Success, started, result["steps"]!.DeepClone(), outcome.Restart).ConfigureAwait(false);
                results.Add(result);
                if (!outcome.Result.Success) break;
            }
            return new JsonObject
            {
                ["state"] = "done", ["passed"] = passed, ["version"] = project.Version, ["tests"] = results,
                ["next"] = passed ? "The build is ready for an upload." : "Fix the package and build it again before an upload. The log can contain output of the installer."
            };
        };
    }

    // ---- Upload -----------------------------------------------------------------------------------------------------

    /// <summary>One app of the upload. Blocker is set when it cannot be uploaded now.</summary>
    private sealed record Planned(Win32AppDefinition App, string? ExistingId, long Bytes, string Test, string? Blocker, string? Fix);

    private sealed record UploadPlan(PackageProject Project, string Digest, Tenant Tenant, bool Update, IReadOnlyList<Planned> Apps);

    private UploadPlan Prepare(string path, string? tenantName, string? app, bool update)
    {
        var (project, digest) = Load(path);
        if (string.IsNullOrWhiteSpace(tenantName))
            tenantName = (project.CustomerName is { } customer ? pc.Customers.Find(customer)?.DefaultTenantName : null) ??
                throw new ActionException("Choose the tenant.", "Ask the user for the tenant name.", "tenant");
        var tenant = pc.Tenants.Find(tenantName.Trim()) ??
            throw new ActionException("Unknown tenant.", "Use the exact name from Settings, Tenants in IntunePrepTool.", "tenant");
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

    /// <summary>What an upload would do, from the package alone. No sign-in, nothing is sent.</summary>
    public JsonObject PlanUpload(string path, string? tenant, string? app, bool update)
    {
        var plan = Prepare(path, tenant, app, update);
        var ready = plan.Apps.All(a => a.Blocker is null);
        var notes = new JsonArray();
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
        if (pc.AskUser is not { } ask) throw new ActionException("This server cannot open the upload window.", "Connect the client again under Settings, AI skills in IntunePrepTool.");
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
