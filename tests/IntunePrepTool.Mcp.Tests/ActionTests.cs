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
    private readonly List<ApprovalRequest> _asked = [];
    private Func<ApprovalRequest, CancellationToken, Task<ApprovalOutcome>> _answer = (request, _) => Task.FromResult(new ApprovalOutcome(ApprovalOutcome.Uploaded, [new(request.Apps[0], "app-1", request.Update, true, null)]));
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
        }, tenants, (request, ct) => { _asked.Add(request); return _answer(request, ct); }));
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
        return Ok(() => _actions.CreateMsi("demo.msi", "contoso", "System-x64", null, null)).GetProperty("path").GetString()!;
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
    public void Missing_or_wrong_input_names_only_the_fields_to_fix()
    {
        Msi("demo.msi", $"Demo|1.0.0|{Code1}|Contoso Ltd");
        Msi("noname.msi", $"|1.0|{Code1}|x");
        Msi("badname.msi", $"A/B|1.0|{Code1}|x");
        Msi("nocode.msi", "Demo|1.0||x");
        Msi("broken.msi", "broken");
        File.WriteAllText(Path.Combine(_base, "outside.msi"), $"Demo|1.0.0|{Code1}|x");
        Error(() => _actions.CreateMsi("demo.msi", null, null, null, null), "customer");
        Error(() => _actions.CreateMsi("demo.msi", "Fabrikam", null, null, null), "customer");
        Error(() => _actions.CreateMsi("demo.msi", "Contoso", "System-x64-2", null, null), "app");
        Error(() => _actions.CreateMsi("noname.msi", "Contoso", null, null, null), "name");
        Error(() => _actions.CreateMsi("badname.msi", "Contoso", null, null, null), "name");
        foreach (var msi in new[] { "nocode.msi", "broken.msi", "absent.msi", "../outside.msi", Path.Combine(_base, "outside.msi"), "demo.exe" })
            Error(() => _actions.CreateMsi(msi, "Contoso", null, null, null), "msi");
        Assert.Empty(Directory.GetDirectories(_root));
        Assert.Equal("System-x86", Ok(() => _actions.CreateMsi("demo.msi", "Contoso", null, "Other", "2")).GetProperty("app").GetString());
        Error(() => _actions.CreateMsi("demo.msi", "Contoso", null, "Other", "2"), "version"); // never overwrites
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

        var result = Ok(() => _actions.Update(path, null, "demo2.msi", null));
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
        Error(() => _actions.Update(path, "2.0.0", null, null), "version");
        Error(() => _actions.Update(path, "1.0.0", null, null), "version");
        Error(() => _actions.Update(path, null, null, null), "version");
    }

    [Fact]
    public void An_msi_with_the_same_file_name_and_another_product_is_reported()
    {
        var path = Create();
        Directory.CreateDirectory(Path.Combine(_root, "new"));
        Msi("new/demo.msi", $"Something else|3.0|{Code1}|x");
        var notes = Ok(() => _actions.Update(path, "3.0", "new/demo.msi", null)).GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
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
        Assert.Contains("System-x64.2.Msi", Error(() => _actions.Update(path, "2", "other6.msi", null), "action").GetRawText());
        Error(() => _actions.Update(path, "2", "other6.msi", "System-x64.9.Msi"), "action");
        Assert.Equal("6", Ok(() => _actions.Update(path, "2", "other6.msi", "system-x64.2.msi")).GetProperty("msi").GetProperty("to").GetString());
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
        Assert.True(PackageActions.Run(() => _actions.Update(path, "9", null, null)).Failed);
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
        Assert.InRange(JsonSerializer.Serialize(tools).Length, 1, 5000);
        Assert.DoesNotContain("ipt_publish", tools.Select(t => t.Name));
        await using (var upload = await ConnectAsync(_work.FullName, McpTools.AllowUpload))
        {
            var all = (await upload.ListToolsAsync(cancellationToken: Token)).Select(t => t.ProtocolTool).ToList();
            Assert.Equal(McpTools.For(AiAccess.Upload).Order(), all.Select(t => t.Name).Order());
            Assert.True(upload.ServerInstructions!.Length <= 512);
            var publish = all.Single(t => t.Name == "ipt_publish").Annotations!;
            Assert.Equal((false, true, true), (publish.ReadOnlyHint, publish.DestructiveHint, publish.OpenWorldHint));
            Assert.True(all.Single(t => t.Name == "ipt_plan_upload").Annotations!.ReadOnlyHint);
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
