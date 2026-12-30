using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Sandbox;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Mcp.Tests;

/// <summary>Create, update, check, build and test with stand-ins for Windows Installer, the Content Prep Tool and Windows Sandbox.</summary>
public sealed class ActionTests : IAsyncLifetime
{
    private sealed class FakeBuilder : IIntuneWinBuilder
    {
        public Func<Task>? During;
        public async Task<string> BuildAsync(string sourceFolder, string setupFile, string outputFolder, IProgress<string>? progress, CancellationToken ct)
        {
            if (During is not null) await During();
            Directory.CreateDirectory(outputFolder);
            var file = Path.Combine(outputFolder, "install.intunewin");
            ZipFile.CreateFromDirectory(sourceFolder, file);
            return file;
        }
    }

    private readonly string _base = Directory.CreateTempSubdirectory("ipt actions ").FullName;
    private readonly string _root;
    private readonly FakeBuilder _builder = new();
    private readonly List<SandboxApp> _tested = [];
    private readonly JobList _jobs = new(TimeSpan.FromSeconds(10));
    private bool _sandbox = true;
    private Func<CancellationToken, Task<SandboxOutcome>> _test = _ => Task.FromResult(Outcome(0, 0));
    private readonly List<AssignmentRequest> _assigned = [];
    private AssignmentOutcome _saved = new(AssignmentOutcome.Saved, ["Add:  Required · All devices"]);
    private readonly List<ApprovalRequest> _asked = [];
    private Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>> _answer = (request, _) => Task.FromResult(new ApprovalOutcome(ApprovalOutcome.Uploaded, [new(request.Apps[0], "app-1", request.Update, true, null)]));
    private readonly List<(SandboxApp App, bool Uninstall, string Script)> _installed = [];
    private string? _template;
    private readonly List<CaptureRequest> _captured = [];
    private Func<CaptureLink, CancellationToken, Task<CaptureOutcome>> _capture = (_, _) => Task.FromResult(new CaptureOutcome(CaptureOutcome.Stopped));
    private InstallOutcome _install = new(true, "Installed and detected.", []);
    private readonly PackageActions _actions;
    private readonly JsonCustomerRepository _customers;

    public ActionTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(_base, "packages")).FullName;
        _customers = new JsonCustomerRepository(Path.Combine(_base, "customers.json"));
        _customers.Save(new Customer { Name = "Contoso", RootFolder = @"C:\Contoso", DefaultTenantName = "Contoso tenant" });
        var tenants = new JsonTenantRepository(Path.Combine(_base, "tenants.json"));
        tenants.Save(new Tenant { Name = "Contoso tenant" });
        tenants.Save(new Tenant { Name = "Fabrikam tenant" });
        _actions = new PackageActions(PackageInspector.Create(_root)!, new ActionServices(_customers, ReadMsi, () => _builder, () => _sandbox, async (app, output, ct) =>
        {
            _tested.Add(app);
            output.Report("installer output with SECRET");
            return await _test(ct);
        }, async (app, output, ct) =>
        {
            await Task.Yield();
            _installed.Add((app, File.Exists(Path.Combine(app.SourceFolder, "uninstall.ps1")), File.ReadAllText(Path.Combine(app.SourceFolder, "install.ps1"))));
            output.Report("installer output with SECRET");
            return _install;
        }, ReadExe, ReadMsix, tenants, (request, ct) => { _asked.Add(request); return _answer(request, ct); }, (request, ct) => { _assigned.Add(request); return Task.FromResult(_saved); }, () => _template, (request, link, ct) => { _captured.Add(request); return _capture(link, ct); }));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _jobs.DisposeAsync();
        Directory.Delete(_base, true);
    }

    // A test MSI is a text file: name|version|code|manufacturer.
    private static MsiMetadata ReadMsi(string path)
    {
        var parts = File.ReadAllText(path).Split('|');
        return parts.Length == 4 ? new(parts[0], parts[1], parts[2], parts[3]) : throw new System.ComponentModel.Win32Exception(1620);
    }

    // A test EXE: MZ|name|version|company|technology. A test MSIX: name|version|publisher|architectures.
    private static ExeMetadata ReadExe(string path) =>
        File.ReadAllText(path).Split('|') is ["MZ", var name, var version, var company, var type] ? new(name, version, company, type.Length == 0 ? null : type) : throw new InvalidDataException();
    private static MsixMetadata ReadMsix(string path) =>
        File.ReadAllText(path).Split('|') is [var name, var version, var publisher, var architectures] ? new(name, publisher, version, $"{name}_1234567890abc", architectures, false, version) : throw new InvalidDataException();
    private void Put(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, name))!);
        File.WriteAllText(Path.Combine(_root, name), text);
    }
    private static UninstallSuggestion Entry(string name, ExeUninstallMode mode = ExeUninstallMode.OtherExe, bool isNew = true, bool quiet = true, InstallContext context = InstallContext.System, string key = "Demo_is1") =>
        new(new(context, "Registry32", key, name, "1.2", "Contoso", "SECRET command", ""), isNew, mode, mode == ExeUninstallMode.MsiExec ? Code1 : @"C:\Program Files\Demo\unins000.exe", quiet ? "/SILENT" : "", quiet);

    private const string Code1 = "{11111111-2222-3333-4444-555555555555}", Code2 = "{AAAAAAAA-2222-3333-4444-555555555555}";
    private void Msi(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text);

    private static SandboxOutcome Outcome(int install, int detect) => new(
        new SandboxTestResult(install == 0 && detect == 0, false, install == 0 ? "Installed, detected and uninstalled." : "Installation: exit code 1603"),
        [new("detectBefore", 1, 1), new("install", install, 12.5), new("detectAfter", detect, 1)], false);

    private JsonElement Ok(Func<JsonObject> action)
    {
        var (data, failed) = PackageActions.Run(action);
        Assert.False(failed, data.GetRawText());
        Assert.DoesNotContain(_base, data.GetRawText());
        return data;
    }

    private JsonElement Error(Func<JsonObject> action, string field)
    {
        var (data, failed) = PackageActions.Run(action);
        Assert.True(failed, data.GetRawText());
        Assert.DoesNotContain(_base, data.GetRawText());
        Assert.Contains(field, data.TryGetProperty("fields", out var fields) ? fields.EnumerateArray().Select(f => f.GetString()) : []);
        return data;
    }

    private string Create()
    {
        Msi("demo.msi", $"Demo|1.0.0|{Code1}|Contoso Ltd");
        return Ok(() => _actions.Create(new("demo.msi"), "contoso", "System-x64", null, null, null)).GetProperty("path").GetString()!;
    }

    private PackageProject Open(string path) => PackageProjectSerializer.Load(Path.Combine(_root, path));

    private async Task<JsonElement> RunAsync(Func<Func<JobList.Job, Task<JsonObject>>> prepare, string kind = "build", bool failed = false)
    {
        var (data, error) = await _jobs.StartAsync(kind, prepare(), CancellationToken.None);
        Assert.Equal(failed, error);
        Assert.DoesNotContain(_base, data.GetRawText());
        Assert.DoesNotContain("SECRET", data.GetRawText());
        return data;
    }

    [Fact]
    public void A_new_package_equals_what_the_wizard_makes()
    {
        var path = Create();
        Assert.Equal("Demo 1.0.0/Demo 1.0.0.iptpkg", path);
        var project = Open(path);
        Assert.Equal(("Demo", "1.0.0", "Contoso Ltd", "Contoso"), (project.Name, project.Version, project.Publisher, project.CustomerName));
        Assert.Equal("System-x64", Assert.Single(project.Targets).Key);
        var msi = Assert.IsType<MsiComponent>(Assert.Single(project.Components));
        Assert.Equal((Code1, "1.0.0"), (msi.ProductCode, msi.ProductVersion));
        Assert.True(File.Exists(msi.MsiPath)); // its own copy
        Assert.StartsWith(Path.Combine(_root, "Demo 1.0.0"), msi.MsiPath);
        Assert.Empty(project.Validate());
        Assert.Empty(Directory.GetFileSystemEntries(_root, ".ipt*"));
    }

    [Fact]
    public void A_package_can_be_for_no_customer() =>
        Assert.Equal(JsonValueKind.Null, Ok(() => _actions.Create(new(Code: "exit 0"), "none", null, "No customer", "1.0", null)).GetProperty("customer").ValueKind);

    [Fact]
    public void Missing_or_wrong_input_names_only_the_fields_to_fix()
    {
        Msi("demo.msi", $"Demo|1.0.0|{Code1}|Contoso Ltd");
        Msi("noname.msi", $"|1.0|{Code1}|x");
        Msi("badname.msi", $"A/B|1.0|{Code1}|x");
        Msi("nocode.msi", "Demo|1.0||x");
        Msi("broken.msi", "broken");
        File.WriteAllText(Path.Combine(_base, "outside.msi"), $"Demo|1.0.0|{Code1}|x");
        Error(() => _actions.Create(new("demo.msi"), null, null, null, null, null), "customer");
        Error(() => _actions.Create(new("demo.msi"), "Fabrikam", null, null, null, null), "customer");
        Error(() => _actions.Create(new("demo.msi"), "Contoso", "System-x64-2", null, null, null), "app");
        Error(() => _actions.Create(new("noname.msi"), "Contoso", null, null, null, null), "name");
        Error(() => _actions.Create(new("badname.msi"), "Contoso", null, null, null, null), "name");
        foreach (var msi in new[] { "nocode.msi", "broken.msi", "absent.msi", "../outside.msi", Path.Combine(_base, "outside.msi"), "demo.exe", "demo.txt", "demo" })
            Error(() => _actions.Create(new(msi), "Contoso", null, null, null, null), "file");
        Assert.Empty(Directory.GetDirectories(_root));
        Assert.Equal("System-x86", Ok(() => _actions.Create(new("demo.msi"), "Contoso", null, "Other", "2", null)).GetProperty("app").GetString());
        Error(() => _actions.Create(new("demo.msi"), "Contoso", null, "Other", "2", null), "version"); // never overwrites
    }

    [Fact]
    public async Task An_update_keeps_the_package_and_replaces_only_the_msi()
    {
        var path = Create();
        var project = Open(path);
        ((MsiComponent)project.Components[0]).InstallArguments = "/qn SERVER=SECRET";
        project.Apps[0].IntuneAppIds["Tenant"] = "id-1";
        PackageProjectSerializer.Save(project, project.FilePath!);
        await RunAsync(() => _actions.Build(path, null));
        var before = File.ReadAllBytes(Path.Combine(_root, path));
        Msi("demo2.msi", $"Demo|2.0.0|{Code2}|Contoso Ltd");

        var result = Ok(() => _actions.Update(path, null, new("demo2.msi"), null));
        Assert.DoesNotContain("SECRET", result.GetRawText());
        Assert.Equal("Demo 2.0.0/Demo 2.0.0.iptpkg", result.GetProperty("path").GetString());
        Assert.False(result.TryGetProperty("notes", out _));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_root, path)));
        var next = Open("Demo 2.0.0/Demo 2.0.0.iptpkg");
        var msi = (MsiComponent)Assert.Single(next.Components);
        Assert.Equal((Code2, "2.0.0", "/qn SERVER=SECRET"), (msi.ProductCode, msi.ProductVersion, msi.InstallArguments));
        Assert.Equal(["demo2.msi"], Directory.GetFiles(Path.GetDirectoryName(msi.MsiPath)!).Select(Path.GetFileName)); // the old MSI does not come along
        Assert.Equal("id-1", next.Apps[0].IntuneAppIds["Tenant"]);
        Assert.Null(next.Apps[0].LastIntuneWin);
        Error(() => _actions.Update(path, "2.0.0", new(), null), "version");
        Error(() => _actions.Update(path, "1.0.0", new(), null), "version");
        Error(() => _actions.Update(path, null, new(), null), "version");
    }

    [Fact]
    public void An_msi_with_the_same_file_name_and_another_product_is_reported()
    {
        var path = Create();
        Directory.CreateDirectory(Path.Combine(_root, "new"));
        Msi("new/demo.msi", $"Something else|3.0|{Code1}|x");
        var notes = Ok(() => _actions.Update(path, "3.0", new("new/demo.msi"), null)).GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        Assert.Contains(notes, n => n.Contains("same ProductCode"));
        Assert.Contains(notes, n => n.Contains("right installer"));
        Assert.StartsWith("Something else", File.ReadAllText(((MsiComponent)Open("Demo 3.0/Demo 3.0.iptpkg").Components[0]).MsiPath));
    }

    [Fact]
    public void With_several_msi_actions_the_client_has_to_choose()
    {
        var project = Open(Create());
        var second = (MsiComponent)project.AddComponent(ComponentKind.Msi, project.Targets[0]);
        Msi("other.msi", $"Other|5|{Code2}|x");
        second.MsiPath = Path.Combine(_root, "other.msi");
        second.ProductCode = Code2;
        PackageProjectSerializer.Save(project, project.FilePath!);
        Msi("other6.msi", $"Other|6|{Code2}|x");
        var path = "Demo 1.0.0/Demo 1.0.0.iptpkg";
        Assert.Contains("System-x64.2.Msi", Error(() => _actions.Update(path, "2", new("other6.msi"), null), "action").GetRawText());
        Error(() => _actions.Update(path, "2", new("other6.msi"), "System-x64.9.Msi"), "action");
        Assert.Equal("6", Ok(() => _actions.Update(path, "2", new("other6.msi"), "system-x64.2.msi")).GetProperty("replaced").GetProperty("to").GetString());
        var next = Open("Demo 2/Demo 2.iptpkg");
        Assert.Equal([Code1, Code2], next.Components.Cast<MsiComponent>().Select(m => m.ProductCode));
    }

    [Fact]
    public async Task Validate_gives_a_fix_per_issue_and_follows_the_build()
    {
        var path = Create();
        Assert.True(Ok(() => _actions.Validate(path)).GetProperty("ready").GetBoolean());
        string State() => Ok(() => _actions.Validate(path)).GetProperty("builds")[0].GetProperty("state").GetString()!;
        Assert.Equal("none", State());
        await RunAsync(() => _actions.Build(path, null));
        Assert.Equal("current", State());

        var project = Open(path);
        project.AddComponent(ComponentKind.Exe, project.Targets[0]);
        PackageProjectSerializer.Save(project, project.FilePath!);
        var data = Ok(() => _actions.Validate(path));
        Assert.False(data.GetProperty("ready").GetBoolean());
        Assert.Contains(data.GetProperty("issues").EnumerateArray(), i => i.GetProperty("at").GetString() == "System-x64.2.Exe" && i.GetProperty("field").GetString() == "exePath");
        Assert.All(data.GetProperty("issues").EnumerateArray(), i => Assert.NotEmpty(i.GetProperty("fix").GetString()!));
        Assert.Equal("outdated", State());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_outside_the_package_folder_never_enter_a_build(bool sourceFolder)
    {
        var path = Create();
        var project = Open(path);
        var secret = Directory.CreateDirectory(Path.Combine(_base, "private")).FullName;
        File.WriteAllText(Path.Combine(secret, "demo.msi"), "private");
        if (sourceFolder) project.SetSourceFolder(project.Targets[0], secret);
        else ((MsiComponent)project.Components[0]).MsiPath = Path.Combine(secret, "demo.msi");
        PackageProjectSerializer.Save(project, project.FilePath!);
        Assert.Contains(Ok(() => _actions.Validate(path)).GetProperty("issues").EnumerateArray(), i => i.GetProperty("field").GetString() == "outsideFolder");
        Assert.True(PackageActions.Run(() => { _actions.Build(path, null); return []; }).Failed);
        Assert.True(PackageActions.Run(() => _actions.Update(path, "9", new(), null)).Failed);
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task Build_then_test_records_the_result_with_the_tested_build()
    {
        var path = Create();
        Assert.True(PackageActions.Run(() => { _actions.Test(path, null); return []; }).Failed); // no build yet
        var build = await RunAsync(() => _actions.Build(path, null));
        Assert.Equal("done", build.GetProperty("state").GetString());
        Assert.True(File.Exists(Path.Combine(_root, build.GetProperty("builds")[0].GetProperty("file").GetString()!)));
        var test = await RunAsync(() => _actions.Test(path, null), "test");
        Assert.True(test.GetProperty("passed").GetBoolean());
        Assert.Equal(["detectBefore", "install", "detectAfter"], test.GetProperty("tests")[0].GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("step").GetString()));
        var app = Assert.Single(_tested);
        Assert.True(File.Exists(Path.Combine(app.SourceFolder, "install.ps1")));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(app.SourceFolder, "..", "test-result.json")))!;
        Assert.Equal(Open(path).Apps[0].LastBuildFingerprint, saved["build"]!.ToString());
        Assert.True(saved["passed"]!.GetValue<bool>());
        Assert.Contains("SECRET", File.ReadAllText(Path.Combine(app.SourceFolder, "..", "test-log.txt"))); // stays on this PC

        // A changed source needs a new build before a test.
        File.AppendAllText(((MsiComponent)Open(path).Components[0]).MsiPath, " ");
        Assert.Contains("changed", PackageActions.Run(() => { _actions.Test(path, null); return []; }).Data.GetRawText());
    }

    [Theory]
    [InlineData("package")]
    [InlineData("removed package")]
    [InlineData("installer")]
    [InlineData("generated")]
    [InlineData("detection")]
    [InlineData("archive")]
    public async Task A_change_during_a_sandbox_test_invalidates_the_pass(string change)
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        await RunAsync(() => _actions.Test(path, null), "test");
        var project = Open(path);
        var archive = project.Apps.Single().LastIntuneWin!;
        var folder = BuildTest.FolderOf(archive);
        var file = change switch
        {
            "package" or "removed package" => Path.Combine(_root, path),
            "installer" => ((MsiComponent)project.Components.Single()).MsiPath,
            "generated" => Path.Combine(folder, "source", "install.ps1"),
            "detection" => Path.Combine(folder, "source", "detection.ps1"),
            _ => archive
        };
        var original = File.ReadAllBytes(file);
        var modified = File.GetLastWriteTimeUtc(file);
        _test = _ =>
        {
            if (change == "removed package") File.Delete(file);
            else File.AppendAllText(file, " "); // Even a valid, re-saved project invalidates the running test.
            return Task.FromResult(Outcome(0, 0));
        };
        var rejected = await RunAsync(() => _actions.Test(path, null), "test", failed: true);
        Assert.Equal("failed", rejected.GetProperty("state").GetString());
        Assert.False(rejected.TryGetProperty("passed", out _));
        Assert.Contains("ipt_build", rejected.GetProperty("next").GetString());
        Assert.Contains("ipt_test", rejected.GetProperty("next").GetString());
        Assert.Empty(Directory.GetFiles(folder, "test-result.json*"));
        Assert.True(File.Exists(Path.Combine(folder, "test-log.txt")));

        // Even restoring the old build must not bring back its previous pass.
        File.WriteAllBytes(file, original);
        File.SetLastWriteTimeUtc(file, modified);
        Assert.False(Ok(() => _actions.PlanUpload(path, null, null, false)).GetProperty("ready").GetBoolean());
        Assert.True(PackageActions.Run(() => { _actions.Publish(path, null, null, false); return []; }).Failed);
        Assert.Empty(_asked);
        _test = _ => Task.FromResult(Outcome(0, 0));
        await RunAsync(() => _actions.Test(path, null), "test");
        Assert.True(Ok(() => _actions.PlanUpload(path, null, null, false)).GetProperty("ready").GetBoolean());
    }

    [Fact]
    public async Task Changes_to_the_first_app_during_the_second_test_block_the_whole_batch()
    {
        var path = Create();
        var project = Open(path);
        var target = project.AddApp(project.Targets[0]).Target;
        var second = (MsiComponent)project.AddComponent(ComponentKind.Msi, target);
        Msi("other.msi", $"Other|5|{Code2}|x");
        second.MsiPath = Path.Combine(_root, "other.msi");
        second.ProductCode = Code2;
        PackageProjectSerializer.Save(project, project.FilePath!);
        await RunAsync(() => _actions.Build(path, null));
        var firstRun = await RunAsync(() => _actions.Test(path, null), "test");
        Assert.Equal(2, firstRun.GetProperty("tests").GetArrayLength());
        Assert.True(firstRun.GetProperty("passed").GetBoolean());
        _tested.Clear();
        _test = _ =>
        {
            if (_tested.Count == 2)
                File.Delete(Path.Combine(_tested[0].SourceFolder, "install.ps1"));
            return Task.FromResult(Outcome(0, 0));
        };
        var rejected = await RunAsync(() => _actions.Test(path, null), "test", failed: true);
        Assert.Equal(2, _tested.Count);
        Assert.Contains("ipt_build", rejected.GetProperty("next").GetString());
        foreach (var app in Open(path).Apps)
            Assert.Empty(Directory.GetFiles(BuildTest.FolderOf(app.LastIntuneWin!), "test-result.json*"));
    }

    [Fact]
    public async Task A_retest_blocks_publication_until_a_new_success_even_if_cancelled()
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        await RunAsync(() => _actions.Test(path, null), "test");
        bool Ready() => Ok(() => _actions.PlanUpload(path, null, null, false)).GetProperty("ready").GetBoolean();
        Assert.True(Ready());

        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _test = async ct =>
        {
            running.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Outcome(0, 0);
        };
        using var stopWaiting = new CancellationTokenSource();
        var job = _jobs.StartAsync("test", _actions.Test(path, null), stopWaiting.Token);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var readyDuringTest = Ready();
        var archive = Open(path).Apps.Single().LastIntuneWin!;
        Assert.ThrowsAny<IOException>(() => { using var other = BuildTest.Begin(archive); });
        stopWaiting.Cancel();
        var id = (await job).Data.GetProperty("job").GetInt32();
        var (cancelled, _) = await _jobs.StatusAsync(id, true, CancellationToken.None);
        Assert.Equal("cancelled", cancelled.GetProperty("state").GetString());
        Assert.False(readyDuringTest);
        Assert.False(Ready());
        Assert.Empty(Directory.GetFiles(BuildTest.FolderOf(archive), "test-result.json*"));
        Assert.True(PackageActions.Run(() => { _actions.Publish(path, null, null, false); return []; }).Failed);
        Assert.Empty(_asked);

        _test = _ => Task.FromResult(Outcome(0, 0));
        await RunAsync(() => _actions.Test(path, null), "test");
        Assert.True(Ready());
        _test = _ => throw new TimeoutException();
        await RunAsync(() => _actions.Test(path, null), "test", failed: true);
        Assert.False(Ready());
    }

    [Fact]
    public async Task A_failed_test_names_the_step_and_the_log()
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        _test = _ => Task.FromResult(Outcome(1603, 1));
        var test = await RunAsync(() => _actions.Test(path, "system-x64"), "test");
        Assert.False(test.GetProperty("passed").GetBoolean());
        Assert.Equal(1603, test.GetProperty("tests")[0].GetProperty("steps")[1].GetProperty("exitCode").GetInt32());
        Assert.True(File.Exists(Path.Combine(_root, test.GetProperty("tests")[0].GetProperty("log").GetString()!)));

        _sandbox = false; // never a fallback to this PC
        Assert.Contains("Nothing was tested", PackageActions.Run(() => { _actions.Test(path, null); return []; }).Data.GetRawText());
    }

    [Fact]
    public async Task A_package_that_is_saved_during_the_build_is_not_overwritten()
    {
        var path = Create();
        var file = Path.Combine(_root, path);
        _builder.During = () => { File.AppendAllText(file, " "); return Task.CompletedTask; };
        var result = await RunAsync(() => _actions.Build(path, null), failed: true);
        Assert.Contains("changed during the build", result.GetRawText());
        Assert.Null(Open(path).Apps[0].LastIntuneWin);
    }

    [Fact]
    public async Task An_upload_is_planned_and_asked_only_for_a_build_that_passed()
    {
        var path = Create();
        string Blocked()
        {
            var data = Ok(() => _actions.PlanUpload(path, null, null, false));
            Assert.False(data.GetProperty("ready").GetBoolean());
            Assert.True(PackageActions.Run(() => { _actions.Publish(path, null, null, false); return []; }).Failed);
            return data.GetProperty("apps")[0].GetProperty("blocked").GetString()!;
        }
        Assert.Contains("no build", Blocked());
        await RunAsync(() => _actions.Build(path, null));
        Assert.Contains("not tested", Blocked());
        _test = _ => Task.FromResult(Outcome(1603, 1));
        await RunAsync(() => _actions.Test(path, null), "test");
        Assert.Contains("failed", Blocked());
        _test = _ => Task.FromResult(Outcome(0, 0));
        await RunAsync(() => _actions.Test(path, null), "test");

        var plan = Ok(() => _actions.PlanUpload(path, null, null, false));
        Assert.True(plan.GetProperty("ready").GetBoolean());
        Assert.Equal("Contoso tenant", plan.GetProperty("tenant").GetString()); // of the customer
        var app = plan.GetProperty("apps")[0];
        Assert.Equal(("System-x64", "new", "passed"), (app.GetProperty("app").GetString(), app.GetProperty("operation").GetString(), app.GetProperty("test").GetString()));
        Assert.True(app.GetProperty("bytes").GetInt64() > 0);
        Assert.Empty(_asked); // planning asks nothing
        Error(() => _actions.PlanUpload(path, "Unknown", null, false), "tenant");

        var done = await RunAsync(() => _actions.Publish(path, "fabrikam tenant", null, false), "publish");
        Assert.Equal("uploaded", done.GetProperty("outcome").GetString());
        Assert.Equal("app-1", done.GetProperty("apps")[0].GetProperty("id").GetString());
        var request = Assert.Single(_asked);
        Assert.Equal(("Fabrikam tenant", false, "System-x64"), (request.Tenant, request.Update, Assert.Single(request.Apps)));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(request.Package))), request.Digest);

        // A new build of the same package has to be tested again.
        await RunAsync(() => _actions.Build(path, null));
        Assert.Contains("not tested", Blocked());
    }

    [Fact]
    public async Task An_update_needs_an_earlier_upload_and_the_same_build_is_not_offered_twice()
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        await RunAsync(() => _actions.Test(path, null), "test");
        Assert.Contains("earlier version", Ok(() => _actions.PlanUpload(path, null, null, true)).GetRawText());
        var project = Open(path);
        project.Apps[0].IntuneAppIds["Contoso tenant"] = "old-1";
        PackageProjectSerializer.Save(project, project.FilePath!);
        var plan = Ok(() => _actions.PlanUpload(path, null, null, true));
        Assert.True(plan.GetProperty("ready").GetBoolean());
        Assert.Equal(("update", "old-1"), (plan.GetProperty("apps")[0].GetProperty("operation").GetString(), plan.GetProperty("apps")[0].GetProperty("existingId").GetString()));

        project.Apps[0].LastUploadUtc = DateTime.UtcNow.AddMinutes(1);
        project.Apps[0].LastUploadTenant = "Contoso tenant";
        PackageProjectSerializer.Save(project, project.FilePath!);
        Assert.Contains("in the tenant already", Ok(() => _actions.PlanUpload(path, null, null, true)).GetRawText());
        Assert.True(Ok(() => _actions.PlanUpload(path, "Fabrikam tenant", null, false)).GetProperty("ready").GetBoolean());
    }

    [Theory]
    [InlineData(ApprovalOutcome.NotUploaded, "did not upload")]
    [InlineData(ApprovalOutcome.Incomplete, "what is missing")]
    [InlineData(ApprovalOutcome.Changed, "again")]
    [InlineData(ApprovalOutcome.AlreadyOpen, "Wait for the user")]
    public async Task The_client_hears_what_the_user_decided(string state, string next)
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        await RunAsync(() => _actions.Test(path, null), "test");
        _answer = (_, _) => Task.FromResult(new ApprovalOutcome(state));
        var result = await RunAsync(() => _actions.Publish(path, null, null, false), "publish");
        Assert.Equal(state, result.GetProperty("outcome").GetString());
        Assert.Contains(next, result.GetProperty("next").GetString());

        _answer = (_, _) => throw new IOException("private");
        Assert.Contains("check the app in Intune", (await RunAsync(() => _actions.Publish(path, null, null, false), "publish", failed: true)).GetRawText());
    }

    [Fact]
    public async Task An_exe_gets_its_silent_arguments_and_its_uninstall_from_the_sandbox()
    {
        Put("setup.exe", "MZ|Demo|1.2.3|Contoso Ltd|inno");
        var created = Ok(() => _actions.Create(new("setup.exe"), "Contoso", "System-x64", null, null, null));
        Assert.Contains("ipt_exe_uninstall", created.GetProperty("next").GetString());
        Assert.Contains("inno", created.GetProperty("notes")[0].GetString());
        var path = created.GetProperty("path").GetString()!;
        Assert.Equal("Demo 1.2.3/Demo 1.2.3.iptpkg", path);
        var exe = (ExeComponent)Assert.Single(Open(path).Components);
        Assert.Equal(("/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART", ExeUninstallMode.Unconfigured), (exe.InstallArguments, exe.UninstallMode));
        Assert.StartsWith(Path.Combine(_root, "Demo 1.2.3"), exe.ExePath);
        Assert.Contains("ipt_exe_uninstall", Ok(() => _actions.Validate(path)).GetRawText());
        Assert.Contains("ipt_exe_uninstall", PackageActions.Run(() => { _actions.Build(path, null); return []; }).Data.GetRawText());

        // Two new entries: the client chooses, without a second Sandbox.
        _install = new(true, "Installed.", [Entry("Demo 1.2.3"), Entry("Demo runtime", ExeUninstallMode.MsiExec), Entry("Windows part", isNew: false), Entry("For users", context: InstallContext.User)]);
        var found = await RunAsync(() => _actions.ExeUninstall(path, null, null), "exe_uninstall");
        Assert.False(found.GetProperty("saved").GetBoolean());
        Assert.Equal(["Demo 1.2.3", "Demo runtime"], found.GetProperty("found").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.False(Assert.Single(_installed).Uninstall); // only the installation
        Assert.Equal(ExeUninstallMode.Unconfigured, ((ExeComponent)Open(path).Components[0]).UninstallMode);
        var saved = await RunAsync(() => _actions.ExeUninstall(path, null, "demo 1.2.3"), "exe_uninstall");
        Assert.True(saved.GetProperty("saved").GetBoolean());
        Assert.Single(_installed);
        exe = (ExeComponent)Open(path).Components[0];
        Assert.Equal((ExeUninstallMode.OtherExe, @"C:\Program Files\Demo\unins000.exe", "/SILENT", "Demo_is1", "Registry32"), (exe.UninstallMode, exe.UninstallExePath, exe.UninstallArguments, exe.DetectionKey, exe.DetectionView));
        await RunAsync(() => _actions.Build(path, null));
        Assert.Equal("passed", (await RunAsync(() => _actions.Test(path, null), "test")).GetProperty("passed").GetBoolean() ? "passed" : "failed");
        Assert.True(Ok(() => _actions.PlanUpload(path, null, null, false)).GetProperty("ready").GetBoolean());
    }

    [Fact]
    public async Task What_the_sandbox_finds_decides_the_next_step()
    {
        Put("setup.exe", "MZ|Demo|1|Contoso|nullsoft");
        var path = Ok(() => _actions.Create(new("setup.exe"), "Contoso", null, null, null, null)).GetProperty("path").GetString()!;
        Task<JsonElement> Look(string? uninstall = null) => RunAsync(() => _actions.ExeUninstall(path, null, uninstall), "exe_uninstall");
        _install = new(false, "Installation: exit code 1", []);
        Assert.Contains("silent arguments", (await Look()).GetProperty("next").GetString());
        _install = new(true, "", []);
        Assert.Contains("registered no uninstall", (await Look()).GetProperty("next").GetString());
        _install = new(true, "", [Entry("Demo", context: InstallContext.User)]);
        Assert.Contains("User app", (await Look()).GetProperty("next").GetString());
        // NSIS registers no silent switch: it is always /S.
        _install = new(true, "", [Entry("Demo", quiet: false)]);
        Assert.True((await Look()).GetProperty("silent").GetBoolean());
        Assert.Equal("/S", ((ExeComponent)Open(path).Components[0]).UninstallArguments);

        // A command from the client needs no Sandbox.
        var before = _installed.Count;
        foreach (var (command, mode, target, arguments) in new[]
        {
            ("setup.exe /remove /S", ExeUninstallMode.SameExe, null, "/remove /S"),
            ("\"%ProgramFiles%\\Demo\\un.exe\" --quiet", ExeUninstallMode.OtherExe, @"%ProgramFiles%\Demo\un.exe", "--quiet"),
            ($"msiexec.exe /x {Code2} /qn /norestart", ExeUninstallMode.MsiExec, null, "/qn /norestart")
        })
        {
            Assert.True((await Look(command)).GetProperty("saved").GetBoolean());
            var exe = (ExeComponent)Open(path).Components[0];
            Assert.Equal((mode, target, arguments, (string?)null), (exe.UninstallMode, exe.UninstallExePath, exe.UninstallArguments, exe.DetectionKey));
            Assert.DoesNotContain(exe.Validate(), v => v.Severity == ValidationSeverity.Error);
        }
        foreach (var wrong in new[] { "other.exe /S", "cmd.exe /c del x", "powershell.exe -c x", "un.exe", "nothing" })
            Error(() => { _actions.ExeUninstall(path, null, wrong); return []; }, "uninstall");
        Assert.Equal(before, _installed.Count);
        _sandbox = false;
        Assert.Contains("Nothing was installed", PackageActions.Run(() => { _actions.ExeUninstall(path, null, null); return []; }).Data.GetRawText());
    }

    [Fact]
    public void An_exe_without_known_arguments_asks_for_them_and_a_manifest_answers()
    {
        Put("setup.exe", "MZ|Demo|1.0|Contoso|");
        Error(() => _actions.Create(new("setup.exe"), "Contoso", null, null, null, null), "arguments");
        Put("noversion.exe", "MZ|Demo||Contoso|burn");
        Error(() => _actions.Create(new("noversion.exe"), "Contoso", null, null, null, null), "version");
        Put("text.exe", "text");
        Error(() => _actions.Create(new("text.exe"), "Contoso", null, null, null, null), "file");
        Assert.Empty(Directory.GetDirectories(_root));
        Put("setup.yaml", "PackageName: Demo app\nPackageVersion: 4.5\nPublisher: Fabrikam\nInstallerType: exe\nInstallers:\n- InstallerSwitches:\n    Silent: --quiet\n");
        var data = Ok(() => _actions.Create(new("setup.exe"), "Contoso", null, null, null, null));
        Assert.Equal(("Demo app", "4.5"), (data.GetProperty("name").GetString(), data.GetProperty("version").GetString()));
        Assert.Equal("--quiet", ((ExeComponent)Open(data.GetProperty("path").GetString()!).Components[0]).InstallArguments);
    }

    [Fact]
    public void A_new_exe_keeps_what_still_fits()
    {
        Put("setup.exe", "MZ|Demo|1.0|Contoso|");
        var path = Ok(() => _actions.Create(new("setup.exe", Arguments: "/quiet KEY=SECRET", Uninstall: "setup.exe /remove"), "Contoso", null, null, null, null)).GetProperty("path").GetString()!;
        Put("new/setup.exe", "MZ|Demo|2.0|Contoso|");
        var update = Ok(() => _actions.Update(path, null, new("new/setup.exe"), null));
        Assert.DoesNotContain("SECRET", update.GetRawText());
        Assert.StartsWith("Run ipt_build.", update.GetProperty("next").GetString());
        var exe = (ExeComponent)Open("Demo 2.0/Demo 2.0.iptpkg").Components[0];
        Assert.Equal(("/quiet KEY=SECRET", ExeUninstallMode.SameExe, "/remove"), (exe.InstallArguments, exe.UninstallMode, exe.UninstallArguments));
        Assert.Contains("2.0", File.ReadAllText(exe.ExePath));

        // A ProductCode belongs to one version.
        var project = Open("Demo 2.0/Demo 2.0.iptpkg");
        Entry("Demo", ExeUninstallMode.MsiExec).ApplyTo((ExeComponent)project.Components[0]);
        PackageProjectSerializer.Save(project, project.FilePath!);
        Put("three/setup.exe", "MZ|Demo|3.0|Contoso|");
        Assert.Contains("ipt_exe_uninstall", Ok(() => _actions.Update("Demo 2.0/Demo 2.0.iptpkg", null, new("three/setup.exe"), null)).GetProperty("next").GetString());
        Assert.Equal(ExeUninstallMode.Unconfigured, ((ExeComponent)Open("Demo 3.0/Demo 3.0.iptpkg").Components[0]).UninstallMode);
        Msi("demo.msi", $"Demo|9|{Code1}|x");
        Error(() => _actions.Update(path, null, new("demo.msi"), null), "file"); // another type
    }

    [Fact]
    public async Task An_msix_becomes_a_64_bit_app_with_its_dependencies()
    {
        Put("app.msix", "Contoso.App|1.2.0.0|CN=\"Contoso, Ltd\", O=Contoso|x64");
        Put("deps/framework.appx", "x");
        Put("deps/settings.json", "{}");
        Error(() => _actions.Create(new("app.msix"), "Contoso", "System-x86", null, null, null), "app");
        Error(() => _actions.Create(new("app.msix", Arguments: "/q"), "Contoso", null, null, null, null), "arguments");
        var data = Ok(() => _actions.Create(new("app.msix", Files: ["deps/framework.appx", "deps/settings.json"]), "Contoso", null, "App", null, null));
        Assert.Equal("System-x64", data.GetProperty("app").GetString());
        var path = data.GetProperty("path").GetString()!;
        var project = Open(path);
        Assert.Equal(("App", "1.2.0.0", "Contoso, Ltd"), (project.Name, project.Version, project.Publisher));
        var msix = (MsixComponent)Assert.Single(project.Components);
        Assert.Equal("Contoso.App_1234567890abc", msix.PackageFamilyName);
        var folder = Path.GetDirectoryName(msix.PackagePath)!;
        Assert.Equal(Path.Combine(folder, "framework.appx"), Assert.Single(msix.DependencyPaths));
        Assert.Equal(["app.msix", "framework.appx", "settings.json"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        Assert.True(Ok(() => _actions.Validate(path)).GetProperty("ready").GetBoolean());

        Put("new/app.msix", "Fabrikam.App|2.0.0.0|CN=Fabrikam|x64");
        var update = Ok(() => _actions.Update(path, null, new("new/app.msix"), null));
        Assert.Equal(("1.2.0.0", "2.0.0.0"), (update.GetProperty("replaced").GetProperty("from").GetString(), update.GetProperty("replaced").GetProperty("to").GetString()));
        Assert.Contains("another product", update.GetProperty("notes").GetRawText());
        msix = (MsixComponent)Open("App 2.0.0.0/App 2.0.0.0.iptpkg").Components[0];
        Assert.Equal("2.0.0.0", msix.MinimumVersion);
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(() => _actions.ExeUninstall(path, null, null)));
    }

    [Fact]
    public async Task PowerShell_comes_from_a_file_or_from_the_client()
    {
        const string code = "Write-Output 'SECRET é'\nexit 0";
        Error(() => _actions.Create(new(Code: code), "Contoso", null, null, null, null), "name");
        Error(() => _actions.Create(new(), "Contoso", null, "Settings", null, null), "code");
        Error(() => _actions.Create(new("a.ps1", Code: code), "Contoso", null, "Settings", null, null), "code");
        Put("data/config.json", "{}");
        var data = Ok(() => _actions.Create(new(Code: code, UninstallCode: "exit 0", Files: ["data/config.json"]), "Contoso", "System-x64", "Settings", null, "IT"));
        Assert.DoesNotContain("SECRET", data.GetRawText());
        var path = data.GetProperty("path").GetString()!;
        Assert.Equal("Settings 1.0.0/Settings 1.0.0.iptpkg", path);
        var script = (PowerShellScriptComponent)Assert.Single(Open(path).Components);
        Assert.Equal((code, "exit 0"), (script.InstallCode, script.UninstallCode));
        Assert.DoesNotContain("SECRET", Ok(() => _actions.Validate(path)).GetRawText());
        await RunAsync(() => _actions.Build(path, null));
        await RunAsync(() => _actions.Test(path, null), "test");
        Assert.True(File.Exists(Path.Combine(_tested[^1].SourceFolder, "config.json")));
        Assert.Contains("script code", Ok(() => _actions.PlanUpload(path, null, null, false)).GetProperty("notes").GetRawText());

        Put("install.ps1", "Write-Output 'two'");
        Put("remove.ps1", "Write-Output 'gone'");
        Error(() => _actions.Update(path, null, new("install.ps1"), null), "version");
        Ok(() => _actions.Update(path, "2.0", new("install.ps1", Uninstall: "remove.ps1"), null));
        var next = (PowerShellScriptComponent)Open("Settings 2.0/Settings 2.0.iptpkg").Components[0];
        Assert.Equal(("Write-Output 'two'", "Write-Output 'gone'", "install.ps1"), (next.InstallCode, next.UninstallCode, next.InstallFileName));
        Assert.NotEqual(script.Id, next.Id);
        Ok(() => _actions.Update(path, "3.0", new(Code: "exit 0"), null)); // the uninstall script stays
        Assert.Equal("exit 0", ((PowerShellScriptComponent)Open("Settings 3.0/Settings 3.0.iptpkg").Components[0]).UninstallCode);
        File.WriteAllBytes(Path.Combine(_root, "bad.ps1"), [0xFF, 0xC3, 0x28]);
        Error(() => _actions.Create(new("bad.ps1"), "Contoso", null, null, null, null), "file");
    }

    [Fact]
    public void Files_that_go_along_stay_inside_the_folder_and_have_their_own_name()
    {
        Msi("demo.msi", $"Demo|1.0|{Code1}|x");
        Put("a/x.txt", "1");
        Put("b/x.txt", "2");
        Put("t.mst", "x");
        File.WriteAllText(Path.Combine(_base, "outside.txt"), "x");
        Error(() => _actions.Create(new("demo.msi", Files: ["../outside.txt"]), "Contoso", null, null, null, null), "files");
        Error(() => _actions.Create(new("demo.msi", Files: ["a/x.txt", "b/x.txt"]), "Contoso", null, null, null, null), "files");
        var path = Ok(() => _actions.Create(new("demo.msi", Files: ["a/x.txt", "t.mst"]), "Contoso", null, null, null, null)).GetProperty("path").GetString()!;
        var msi = (MsiComponent)Open(path).Components[0];
        Assert.Equal("t.mst", Path.GetFileName(msi.MstPath));
        Assert.Equal(["demo.msi", "t.mst", "x.txt"], Directory.GetFiles(Path.GetDirectoryName(msi.MsiPath)!).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Assignments_are_only_proposed_for_an_app_that_the_package_uploaded()
    {
        var path = Create();
        PackageActions.TargetInput all = new("all_devices", null, "required", null, null), group = new("user_group", " SG Users ", "available", null, null);
        void Wrong(string field, IReadOnlyList<PackageActions.TargetInput> set, IReadOnlyList<PackageActions.TargetInput>? remove = null) =>
            Error(() => { _actions.ChangeAssignments(path, null, null, set, remove ?? []); return []; }, field);
        Wrong("tenant", [all]); // not uploaded yet
        var project = Open(path);
        project.Apps[0].IntuneAppIds["Contoso tenant"] = "app-1";
        PackageProjectSerializer.Save(project, project.FilePath!);
        Wrong("set", []);
        Wrong("set", [all, all]);
        Wrong("set", [group], [new("device_group", "sg users", null, null, null)]);
        Wrong("set", [new("everyone", null, "required", null, null)]);
        Wrong("set", [new("all_devices", null, null, null, null)]);
        Wrong("set", [new("device_group", null, "required", null, null)]);
        Wrong("set", [new("all_devices", "SG", "required", null, null)]);
        Wrong("set", [new("all_users", null, "required", "Win11", null)]);
        Wrong("remove", [], [new("all_devices", null, "required", null, null)]);
        Assert.Empty(_assigned);

        var done = await RunAsync(() => _actions.ChangeAssignments(path, null, "System-x64", [all, group], [new("exclude_group", "Old", null, null, null)]), "change_assignments");
        Assert.Equal(("saved", 1), (done.GetProperty("outcome").GetString(), done.GetProperty("changes").GetArrayLength()));
        var request = Assert.Single(_assigned);
        Assert.Equal(("Contoso tenant", "app-1", 3), (request.Tenant, request.AppId, request.Changes.Count));
        Assert.Equal(new AssignmentChange(false, AssignmentTargetKind.UserGroup, false, "SG Users", AssignmentIntent.Available), request.Changes[1]);
        Assert.True(request.Changes[2] is { Remove: true, Exclude: true, Group: "Old" });
        // The request survives the trip to the other process.
        Assert.Equal(request.Changes, JsonSerializer.Deserialize<AssignmentRequest>(JsonSerializer.Serialize(request))!.Changes);

        _saved = new(AssignmentOutcome.Saved, null, Edited: true);
        done = await RunAsync(() => _actions.ChangeAssignments(path, null, null, [all], []), "change_assignments");
        Assert.True(done.GetProperty("editedByUser").GetBoolean());
        Assert.False(done.TryGetProperty("changes", out _)); // other group names stay with the user
        _saved = new(AssignmentOutcome.NotSaved);
        Assert.Contains("did not save", (await RunAsync(() => _actions.ChangeAssignments(path, null, null, [all], []), "change_assignments")).GetProperty("next").GetString());
    }

    [Fact]
    public void Documentation_uses_the_chosen_template_and_never_replaces_a_document()
    {
        var path = Create();
        string Text(JsonElement answer)
        {
            using var zip = ZipFile.OpenRead(Path.Combine(_root, answer.GetProperty("file").GetString()!));
            using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
            return reader.ReadToEnd();
        }
        var standard = Ok(() => _actions.Document(path, false));
        Assert.Equal("standard", standard.GetProperty("template").GetString());
        Assert.Contains("not every app has a build", standard.GetProperty("next").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{{", Text(standard));

        _template = Path.Combine(_base, "house style SECRET.docx");
        using (var zip = ZipFile.Open(_template, ZipArchiveMode.Create))
        {
            void Add(string name, string text) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(text); }
            Add("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>""");
            Add("word/document.xml", """<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>House style: {{Package.Name}} {{SECRETFIELD}}</w:t></w:r></w:p></w:body></w:document>""");
        }
        var own = Ok(() => _actions.Document(path, false));
        Assert.Equal("own", own.GetProperty("template").GetString());
        Assert.NotEqual(standard.GetProperty("file").GetString(), own.GetProperty("file").GetString());
        Assert.Contains("House style: ", Text(own));
        Assert.Contains("1 problem", own.GetProperty("notes")[0].GetString());
        Assert.DoesNotContain("SECRET", own.GetRawText());
        Assert.Equal("standard", Ok(() => _actions.Document(path, true)).GetProperty("template").GetString());

        // Never quietly another look than the user chose.
        var before = Directory.GetFiles(_root, "*.docx", SearchOption.AllDirectories).Length;
        File.WriteAllText(_template, "no Word file");
        Error(() => _actions.Document(path, false), "standard");
        File.Delete(_template);
        Error(() => _actions.Document(path, false), "standard");
        Assert.Equal(before, Directory.GetFiles(_root, "*.docx", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task A_capture_tells_the_client_whose_turn_it_is_and_passes_on_what_the_user_says()
    {
        var path = Create();
        // Longer than the test may take: every answer below has to come at once.
        await using var jobs = new JobList(TimeSpan.FromSeconds(60));
        var steps = System.Threading.Channels.Channel.CreateUnbounded<CaptureStep>();
        _capture = async (link, ct) =>
        {
            link.Connect(step => steps.Writer.TryWrite(step));
            link.Report(new(CaptureState.Install, 0, 1));
            await Task.Delay(50, ct);
            link.Report(new(CaptureState.Setup, 0, 2));
            Assert.Equal(new CaptureStep(CaptureStep.Show, 1), await steps.Reader.ReadAsync(ct));
            link.Report(new(CaptureState.Compare, 0, 3));
            link.Report(new(CaptureState.Review, 0, 4));
            Assert.Equal(new CaptureStep(CaptureStep.Show, 2), await steps.Reader.ReadAsync(ct));
            link.Report(new(CaptureState.Compare, 0, 5));
            link.Report(new(CaptureState.Review, 7, 6));
            Assert.Equal(new CaptureStep(CaptureStep.Add, 3), await steps.Reader.ReadAsync(ct));
            return new(CaptureOutcome.Added, [new("System-x64", false, 2, 1), new("User-x64", true, 4, 0)]);
        };
        async Task<JsonElement> Step(string step)
        {
            var (job, send) = _actions.CaptureStepOf(path, step);
            var (data, failed) = await jobs.StatusAsync(job, false, CancellationToken.None, send).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(failed);
            return data;
        }
        Error(() => { _actions.CaptureStepOf(path, CaptureStep.Show); return []; }, "step");
        var started = (await jobs.StartAsync("capture", _actions.Capture(path, null), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20))).Data;
        Assert.Equal("running", started.GetProperty("state").GetString());
        Assert.Contains("end your turn and wait", started.GetProperty("next").GetString());
        Error(() => { _actions.CaptureStepOf(path, CaptureStep.Add); return []; }, "step"); // nothing proposed yet
        Assert.True((await jobs.StartAsync("build", _actions.Build(path, null), CancellationToken.None)).Failed); // one Sandbox at a time

        Assert.Contains("no changes", (await Step(CaptureStep.Show)).GetProperty("stage").GetString());
        Error(() => { _actions.CaptureStepOf(path, CaptureStep.Add); return []; }, "step");
        Assert.Contains("7 changes", (await Step(CaptureStep.Show)).GetProperty("stage").GetString());
        var done = await Step(CaptureStep.Add);
        Assert.Equal(("done", "added"), (done.GetProperty("state").GetString(), done.GetProperty("outcome").GetString()));
        Assert.True(done.GetProperty("added")[1].GetProperty("newApp").GetBoolean());
        Assert.Contains("User-x64 app", done.GetProperty("next").GetString());
        // The user clicked in the Sandbox and says so afterwards: the same result again, and nothing is sent.
        Assert.Equal("added", (await Step(CaptureStep.Add)).GetProperty("outcome").GetString());
        Assert.False(steps.Reader.TryRead(out _));
        Assert.Equal(["System-x64"], Assert.Single(_captured).Apps);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(_root, path)))), _captured[0].Digest);
    }

    [Fact]
    public async Task Captured_settings_can_become_a_package_of_their_own()
    {
        var path = Create();
        _capture = (_, _) => Task.FromResult(new CaptureOutcome(CaptureOutcome.Added, [new("User-x64", false, 3, 0)], Path.Combine(_root, "Demo settings 1.0", "Demo settings 1.0.iptpkg")));
        var done = await RunAsync(() => _actions.Capture(path, null, separate: true), "capture");
        Assert.Equal("Demo settings 1.0/Demo settings 1.0.iptpkg", done.GetProperty("path").GetString());
        Assert.Contains("both have to be assigned", done.GetProperty("next").GetString());
        Assert.Equal(Path.GetFullPath(_root), Path.GetFullPath(Assert.Single(_captured).NewPackageFolder!));
        await RunAsync(() => _actions.Capture(path, null), "capture");
        Assert.Null(_captured[1].NewPackageFolder);
    }

    [Fact]
    public async Task A_capture_is_checked_first_and_reports_how_it_ended()
    {
        var path = Create();
        _sandbox = false;
        Assert.True(PackageActions.Run(() => { _actions.Capture(path, null); return []; }).Failed);
        _sandbox = true;
        foreach (var (outcome, state, text) in new[] { (CaptureOutcome.Stopped, "done", "did not change"), (CaptureOutcome.AlreadyOpen, "done", "open already"), (CaptureOutcome.Changed, "done", "Start the capture again"), (CaptureOutcome.Failed, "failed", "showed the message") })
        {
            _capture = (_, _) => Task.FromResult(new CaptureOutcome(outcome));
            await using var jobs = new JobList(TimeSpan.FromSeconds(10));
            var data = (await jobs.StartAsync("capture", _actions.Capture(path, null), CancellationToken.None)).Data;
            Assert.Equal(state, data.GetProperty("state").GetString());
            Assert.Contains(text, data.GetProperty("next").GetString());
        }
        // The client hears why, but only as one of the known codes.
        foreach (var (reason, known) in new[] { (CaptureProblem.SandboxClosed, true), (CaptureProblem.Saving, true), (@"C:\Users\SECRET", false) })
        {
            _capture = (_, _) => Task.FromResult(new CaptureOutcome(CaptureOutcome.Failed, Reason: reason));
            await using var jobs = new JobList(TimeSpan.FromSeconds(10));
            var data = (await jobs.StartAsync("capture", _actions.Capture(path, null), CancellationToken.None)).Data;
            Assert.Equal(known ? reason : null, data.TryGetProperty("reason", out var code) ? code.GetString() : null);
            Assert.DoesNotContain("SECRET", data.GetRawText());
        }
    }

    [Fact]
    public async Task Long_jobs_return_a_number_run_one_at_a_time_and_can_be_cancelled()
    {
        var path = Create();
        await RunAsync(() => _actions.Build(path, null));
        await using var jobs = new JobList(TimeSpan.FromMilliseconds(50));
        _test = async ct => { await Task.Delay(Timeout.Infinite, ct); return Outcome(0, 0); };
        var (data, failed) = await jobs.StartAsync("test", _actions.Test(path, null), CancellationToken.None);
        Assert.False(failed);
        Assert.Equal("running", data.GetProperty("state").GetString());
        var id = data.GetProperty("job").GetInt32();
        for (var i = 0; i < 100 && data.GetProperty("stage").GetString() == "starting"; i++) data = (await jobs.StatusAsync(id, false, CancellationToken.None)).Data;
        Assert.Contains("System-x64", data.GetProperty("stage").GetString());
        Assert.True((await jobs.StartAsync("build", _actions.Build(path, null), CancellationToken.None)).Failed);
        Assert.True((await jobs.StatusAsync(99, false, CancellationToken.None)).Failed);
        await jobs.StatusAsync(id, true, CancellationToken.None);
        for (var i = 0; i < 100; i++)
        {
            data = (await jobs.StatusAsync(id, false, CancellationToken.None)).Data;
            if (data.GetProperty("state").GetString() == "cancelled") break;
        }
        Assert.Equal("cancelled", data.GetProperty("state").GetString());
        Assert.False(File.Exists(Path.Combine(_tested[0].SourceFolder, "..", "test-result.json")));
    }
}

public sealed partial class ServerTests
{
    [Fact]
    public async Task Changing_tools_need_the_permission_and_describe_themselves_briefly()
    {
        await using (var read = await ConnectAsync(_work.FullName))
        {
            Assert.Equal(McpTools.For(AiAccess.Read), (await read.ListToolsAsync(cancellationToken: Token)).Select(t => t.Name));
            await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => read.CallToolAsync("ipt_build", new Dictionary<string, object?> { ["path"] = "a.iptpkg" }, cancellationToken: Token).AsTask());
            Assert.DoesNotContain("ipt_build", read.ServerInstructions);
        }
        await using var client = await ConnectAsync(_work.FullName, McpTools.AllowChanges);
        var tools = (await client.ListToolsAsync(cancellationToken: Token)).Select(t => t.ProtocolTool).ToList();
        Assert.Equal(McpTools.For(AiAccess.Build), tools.Select(t => t.Name));
        Assert.All(tools, t => Assert.Equal(McpTools.For(AiAccess.Read).Contains(t.Name), t.Annotations!.ReadOnlyHint));
        Assert.True(client.ServerInstructions!.Length <= 512, "Codex shows the first 512 characters.");
        Assert.InRange(JsonSerializer.Serialize(tools).Length, 1, 7500);
        Assert.DoesNotContain("ipt_publish", tools.Select(t => t.Name));
        await using (var upload = await ConnectAsync(_work.FullName, McpTools.AllowUpload))
        {
            var all = (await upload.ListToolsAsync(cancellationToken: Token)).Select(t => t.ProtocolTool).ToList();
            Assert.Equal(McpTools.For(AiAccess.Upload).Order(), all.Select(t => t.Name).Order());
            Assert.True(upload.ServerInstructions!.Length <= 512);
            var publish = all.Single(t => t.Name == "ipt_publish").Annotations!;
            Assert.Equal((false, true, true), (publish.ReadOnlyHint, publish.DestructiveHint, publish.OpenWorldHint));
            Assert.True(all.Single(t => t.Name == "ipt_plan_upload").Annotations!.ReadOnlyHint);
            Assert.InRange(JsonSerializer.Serialize(all).Length, 1, 11000);
            foreach (var set in new object[] { "all", new[] { "all" }, new object[] { new { target = "all_devices" } }, new object[] { new { target = "everyone", intent = "required" } }, new object[] { new { target = "all_devices", intent = "required", id = "x" } } })
                await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => upload.CallToolAsync("ipt_change_assignments", new Dictionary<string, object?> { ["path"] = "a.iptpkg", ["set"] = set }, cancellationToken: Token).AsTask());
            Assert.True((await upload.CallToolAsync("ipt_change_assignments", new Dictionary<string, object?> { ["path"] = "a.iptpkg", ["set"] = new object[] { new { target = "all_devices", intent = "required" } } }, cancellationToken: Token)).IsError);
        }
        foreach (var arguments in new[] { new Dictionary<string, object?>(), new() { ["path"] = 5 }, new() { ["path"] = "a.iptpkg", ["other"] = "private" } })
        {
            var error = await Assert.ThrowsAsync<ModelContextProtocol.McpProtocolException>(() => client.CallToolAsync("ipt_build", arguments, cancellationToken: Token).AsTask());
            Assert.DoesNotContain("private", error.Message);
        }
        var missing = await client.CallToolAsync("ipt_validate", new Dictionary<string, object?> { ["path"] = "absent.iptpkg" }, cancellationToken: Token);
        Assert.True(missing.IsError);
        Assert.Contains("relative .iptpkg path", Assert.IsType<JsonElement>(missing.StructuredContent).GetProperty("error").GetString());
    }
}
