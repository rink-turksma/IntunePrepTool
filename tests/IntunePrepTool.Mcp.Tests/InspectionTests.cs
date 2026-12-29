using System.IO.Compression;
using System.Text;
using System.Text.Json;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace IntunePrepTool.Mcp.Tests;

public sealed partial class ServerTests
{
    private async Task<JsonElement> InspectAsync(McpClient client, string path, bool error = false)
    {
        var result = await client.CallToolAsync("ipt_inspect", new Dictionary<string, object?> { ["path"] = path },
            cancellationToken: Token);
        Assert.Equal(error, result.IsError == true);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        var data = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.True(JsonElement.DeepEquals(data, JsonElement.Parse(text)));
        Assert.DoesNotContain("private", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_work.Name, text);
        if (error) Assert.Equal("error", Assert.Single(data.EnumerateObject()).Name);
        return data;
    }

    [Fact]
    public async Task Word_documentation_requires_build_access_and_returns_the_saved_document_over_stdio()
    {
        var folder = _work.CreateSubdirectory("demo packages");
        var package = Path.Combine(folder.FullName, "Demo.iptpkg");
        var project = new PackageProject { Name = "Example Tool", Version = "2.3", CustomerName = "Demo" };
        var script = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, project.Targets.Single());
        script.InstallCode = "Write-Host 'private-script'";
        PackageProjectSerializer.Save(project, package);
        var before = File.ReadAllBytes(package);
        var input = new Dictionary<string, object?> { ["path"] = "demo packages/Demo.iptpkg", ["standard"] = true };
        await using (var read = await ConnectAsync(_work.FullName))
        {
            Assert.DoesNotContain(await read.ListToolsAsync(cancellationToken: Token), t => t.Name == "ipt_document");
            var error = await Assert.ThrowsAsync<McpProtocolException>(() =>
                read.CallToolAsync("ipt_document", input, cancellationToken: Token).AsTask());
            Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
            Assert.Empty(folder.EnumerateFiles("*.docx"));
        }

        await using var build = await ConnectAsync(_work.FullName, McpTools.AllowChanges);
        var tools = await build.ListToolsAsync(cancellationToken: Token);
        Assert.Contains(tools, t => t.Name == "ipt_document");
        Assert.DoesNotContain(tools, t => t.Name == "ipt_publish");
        var result = await build.CallToolAsync("ipt_document", input, cancellationToken: Token);
        Assert.NotEqual(true, result.IsError);
        var data = Assert.IsType<JsonElement>(result.StructuredContent);
        Assert.Equal("standard", data.GetProperty("template").GetString());
        Assert.DoesNotContain("private-script", data.GetRawText());
        var relative = data.GetProperty("file").GetString()!;
        Assert.False(Path.IsPathRooted(relative));
        var document = Assert.Single(folder.EnumerateFiles("*.docx"));
        Assert.Equal(document.FullName, Path.GetFullPath(relative, _work.FullName));
        using var archive = ZipFile.OpenRead(document.FullName);
        using var reader = new StreamReader(archive.GetEntry("word/document.xml")!.Open());
        var xml = await reader.ReadToEndAsync(Token);
        Assert.Contains("Example Tool", xml);
        Assert.DoesNotContain("private-script", xml);
        Assert.Equal(before, File.ReadAllBytes(package));
    }

    [Fact]
    public async Task Inspection_exposes_only_selected_metadata_and_never_changes_the_package()
    {
        var project = new PackageProject { Name = "Demo", Version = "2.3", CustomerName = "Example", Description = "private" };
        var first = project.Targets.Single();
        var second = project.AddApp(first);
        var user = project.AddApp(new AppTarget(InstallContext.User, PackageArchitecture.X86));
        var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, first);
        msi.InstallArguments = "PASSWORD=private";
        msi.Notes = "private";
        msi.DisplayName = "private";
        var script = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, second.Target);
        script.InstallCode = "Write-Host 'private'";
        script.UninstallCode = "throw 'private'";
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, user.Target);
        registry.Entries.Add(new() { KeyPath = @"Software\private", ValueName = "private", Value = "private" });
        user.IntuneAppIds["private"] = "private";
        user.SourceFolder = @"\\private\inaccessible";
        user.CompanyPortalDescription = "private";
        var path = Path.Combine(_work.FullName, "test packages", "demo.iptpkg");
        PackageProjectSerializer.Save(project, path);
        var before = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        await using var client = await ConnectAsync(_work.FullName);
        var tools = await client.ListToolsAsync(cancellationToken: Token);
        var inspect = Assert.Single(tools, t => t.Name == "ipt_inspect").ProtocolTool;
        Assert.True(inspect.Annotations?.ReadOnlyHint);
        Assert.False(inspect.Annotations?.OpenWorldHint);
        Assert.False(inspect.InputSchema.GetProperty("additionalProperties").GetBoolean());
        var info = await client.CallToolAsync("ipt_info", cancellationToken: Token);
        var names = Assert.IsType<JsonElement>(info.StructuredContent).GetProperty("tools");
        Assert.Equal(tools.Select(t => t.Name), names.EnumerateArray().Select(n => n.GetString()));

        var data = await InspectAsync(client, "test packages/demo.iptpkg");
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""
            {"schema":1,"name":"Demo","version":"2.3","customer":"Example",
             "apps":[{"key":"System-x64","actions":["Msi"]},{"key":"System-x64-2","actions":["PowerShellScript"]},
                     {"key":"User-x86","actions":["Registry"]}],
             "issues":["System-x64.1.Msi.msiPath","System-x64.1.Msi.productCode"],"truncated":false}
            """), data), data.GetRawText());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Single(_work.EnumerateFiles("*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Missing_customer_and_duplicate_names_are_reported_without_echoing_names()
    {
        var project = new PackageProject { Name = "Demo", CustomerName = " " };
        var first = project.Targets.Single();
        project.Apps.Single().Name = "private";
        project.AddApp(first).Name = "PRIVATE";
        project.AddComponent(ComponentKind.Exe, first);
        PackageProjectSerializer.Save(project, Path.Combine(_work.FullName, "demo.iptpkg"));
        await using var client = await ConnectAsync(_work.FullName);
        var data = await InspectAsync(client, "demo.iptpkg");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("customer").ValueKind);
        Assert.Equal(["customer", "duplicateAppName", "System-x64.1.Exe.exePath", "System-x64.1.Exe.uninstallMode",
            "System-x64-2.actions"], data.GetProperty("issues").EnumerateArray().Select(i => i.GetString()));
    }

    [Fact]
    public async Task Unavailable_or_relative_roots_keep_inspection_disabled()
    {
        foreach (var root in new[] { ".", _work.FullName + "-missing", Path.GetPathRoot(_work.FullName)!, @"\\private\share" })
        {
            await using var client = await ConnectAsync(root);
            Assert.Equal("ipt_info", Assert.Single(await client.ListToolsAsync(cancellationToken: Token)).Name);
        }
    }

    [Fact]
    public async Task Rejects_paths_outside_root_and_invalid_arguments_then_reads_legacy_bom_package()
    {
        var folder = _work.CreateSubdirectory("allowed");
        var outside = Path.Combine(_work.FullName, "private.iptpkg");
        const string json = """{"schemaVersion":1,"name":"Demo","components":[]}""";
        File.WriteAllText(outside, json);
        File.WriteAllText(Path.Combine(folder.FullName, "private.json"), json);
        File.WriteAllText(Path.Combine(folder.FullName, "demo.iptpkg"), json, Encoding.UTF8);
        await using var client = await ConnectAsync(folder.FullName);
        foreach (var path in new[] { outside, "../private.iptpkg", @"..\private.iptpkg", @"\\private\demo.iptpkg",
            "private.json", "private.json:demo.iptpkg", "none.iptpkg", "demo.iptpkg/../demo.iptpkg" })
            await InspectAsync(client, path, error: true);
        foreach (var args in new Dictionary<string, object?>[]
            { new(), new() { ["path"] = 42 }, new() { ["path"] = "demo.iptpkg", ["root"] = "private" } })
        {
            var ex = await Assert.ThrowsAsync<McpProtocolException>(() =>
                client.CallToolAsync("ipt_inspect", args, cancellationToken: Token).AsTask());
            Assert.Equal(McpErrorCode.InvalidParams, ex.ErrorCode);
            Assert.DoesNotContain("private", ex.Message);
        }
        var result = await InspectAsync(client, "demo.iptpkg");
        Assert.Equal("System-x64", result.GetProperty("apps")[0].GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("version").ValueKind);
        Assert.Contains("version", result.GetProperty("issues").EnumerateArray().Select(i => i.GetString()));
        Assert.Equal(json, File.ReadAllText(Path.Combine(folder.FullName, "demo.iptpkg")));
    }

    [Fact]
    public async Task Malformed_newer_or_oversized_input_produces_only_a_short_safe_error()
    {
        const string name = "private.iptpkg";
        var path = Path.Combine(_work.FullName, name);
        await using var client = await ConnectAsync(_work.FullName);
        foreach (var json in new[] { "{}", "private", """{"schemaVersion":999,"name":"private","components":[]}""",
            """{"name":"private","components":[null]}""", """{"name":"private","components":[],"components":[]}""" })
        {
            File.WriteAllText(path, json);
            await InspectAsync(client, name, error: true);
        }
        using (var file = File.Create(path)) file.SetLength(8 * 1024 * 1024 + 1);
        var error = await InspectAsync(client, name, error: true);
        Assert.Contains("8 MiB", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Large_summaries_are_bounded_and_marked_incomplete()
    {
        var project = new PackageProject { Name = "Demo" };
        var target = project.Targets.Single();
        for (int i = 0; i < 30; i++) project.AddComponent(ComponentKind.PowerShellScript, target);
        PackageProjectSerializer.Save(project, Path.Combine(_work.FullName, "demo.iptpkg"));
        await using var client = await ConnectAsync(_work.FullName);
        var result = await InspectAsync(client, "demo.iptpkg");
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(16, result.GetProperty("apps")[0].GetProperty("actions").GetArrayLength());
        Assert.Equal(16, result.GetProperty("issues").GetArrayLength());
    }
}
