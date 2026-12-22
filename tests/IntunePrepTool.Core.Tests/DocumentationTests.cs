using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using IntunePrepTool.Core.Documentation;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Tests;

public sealed class DocumentationTests
{
    private static readonly AppTarget System32 = new(InstallContext.System, PackageArchitecture.X86);
    private static readonly AppTarget User = new(InstallContext.User, PackageArchitecture.X86);

    private static PackageProject Project()
    {
        var project = new PackageProject { Name = "VLC & <friends>", Version = "3.0.24", Publisher = "VideoLAN", CustomerName = "Contoso" };
        project.AddApp(System32);
        project.AddApp(User);
        foreach (var extra in project.Targets.Where(t => t != System32 && t != User).ToList()) project.RemoveApp(extra);
        var exe = (ExeComponent)project.AddComponent(ComponentKind.Exe, System32);
        exe.ExePath = @"C:\Users\someone\Downloads\vlc-3.0.24-win64.exe";
        exe.InstallArguments = "/S LICENSEKEY=ABC-123 /password:hunter2";
        exe.UninstallMode = ExeUninstallMode.OtherExe;
        exe.UninstallExePath = @"C:\Program Files\VideoLAN\VLC\uninstall.exe";
        exe.UninstallArguments = "/S";
        var registry = (RegistryComponent)project.AddComponent(ComponentKind.Registry, User);
        registry.Entries.Add(new() { KeyPath = @"Software\VLC", ValueName = "Mode", Value = "1", ValueKind = RegistryValueKind.DWord });
        registry.Entries.Add(new() { KeyPath = @"Software\VLC", ValueName = "ApiToken", Value = "topsecret" });
        var script = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, User);
        script.SetCode(false, "Write-Output 'do not publish this code'");
        project.FindApp(User)!.Assignments["Contoso tenant"] = [new() { Intent = AssignmentIntent.Available, Target = AssignmentTargetKind.AllDevices }];
        return project;
    }

    private static PackageDocument Data() => new(Project(), "Rink", new DateTime(2026, 12, 22));

    private static byte[] Template(string body, string type = "document", bool macro = false)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
            Add("[Content_Types].xml", $"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.{type}.main+xml"/></Types>""");
            Add("word/document.xml", $"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{body}</w:body></w:document>""");
            if (macro) Add("word/vbaProject.bin", "x");
        }
        return stream.ToArray();
    }

    private static string P(params string[] runs) => "<w:p>" + string.Concat(runs.Select(r => $"<w:r><w:t>{r}</w:t></w:r>")) + "</w:p>";

    private static List<string> Paragraphs(byte[] document)
    {
        using var zip = new ZipArchive(new MemoryStream(document));
        using var stream = zip.GetEntry("word/document.xml")!.Open();
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        return XDocument.Load(stream).Descendants(w + "p").Select(p => string.Concat(p.Descendants().Where(e => e.Name == w + "t" || e.Name == w + "br")
            .Select(e => e.Name == w + "br" ? "|" : e.Value))).ToList();
    }

    [Fact]
    public void Default_template_is_valid_and_leaves_no_fields()
    {
        Assert.Empty(WordTemplate.Check(WordTemplate.Default()));
        var result = WordTemplate.Fill(WordTemplate.Default(), Data());
        if (Environment.GetEnvironmentVariable("IPT_SAMPLE_DOCX") is { Length: > 0 } sample) File.WriteAllBytes(sample, result);
        var text = string.Join("\n", Paragraphs(result));
        Assert.DoesNotContain("{{", text);
        Assert.Contains("VLC & <friends> 3.0.24", text);
        Assert.Contains("vlc-3.0.24-win64.exe", text);
        Assert.Contains("Contoso tenant", text);
        Assert.Contains("None", text); // no assignments for the System app
    }

    [Fact]
    public void Secrets_code_and_local_folders_stay_out_of_the_document()
    {
        var text = string.Join("\n", Paragraphs(WordTemplate.Fill(WordTemplate.Default(), Data())));
        foreach (var secret in new[] { "ABC-123", "hunter2", "topsecret", "do not publish", "someone" }) Assert.DoesNotContain(secret, text);
        Assert.Contains("LICENSEKEY=•••", text);
        Assert.Contains("ApiToken = •••", text);
        Assert.Contains("Mode = 1", text);
    }

    [Theory]
    [InlineData("/qn /norestart", "/qn /norestart")]
    [InlineData("/i a.msi PIDKEY=\"A B\" ALLUSERS=1", "/i a.msi PIDKEY=••• ALLUSERS=1")]
    [InlineData("--token abc --silent", "--token ••• --silent")]
    [InlineData("--accept-license --silent", "--accept-license --silent")]
    public void Only_values_of_secret_arguments_are_masked(string input, string expected) => Assert.Equal(expected, PackageDocument.Mask(input));

    [Fact]
    public void Fields_split_over_runs_and_repeated_rows_are_filled()
    {
        var template = Template(P("Doc {{Pack", "age.", "Name}} v{{package.version}}!") + P("{{#Apps}}") + P("{{App.Number}}: {{App.Name}}") +
            "<w:tbl><w:tr><w:tc>" + P("{{Install.Number}} {{Install.Title}}") + "</w:tc><w:tc>" + P("{{Install.Details}}") + "</w:tc></w:tr></w:tbl>" +
            P("- {{Assignment.Title}}") + P("{{/Apps}}") + P("End"));
        Assert.Empty(WordTemplate.Check(template));
        var result = Paragraphs(WordTemplate.Fill(template, Data()));
        Assert.Equal("Doc VLC & <friends> v3.0.24!", result[0]);
        Assert.StartsWith("1: ", result[1]);
        Assert.Equal("1 vlc-3.0.24-win64.exe", result[2]);
        Assert.Contains("|Arguments: /S", result[3]);
        Assert.Equal("- None", result[4]);
        Assert.StartsWith("2: ", result[5]);
        Assert.Equal(2, result.Count(r => r.StartsWith("1 ", StringComparison.Ordinal))); // numbering restarts per app
        Assert.Contains(result, r => r.StartsWith("2 Registry", StringComparison.Ordinal));
        Assert.Equal("End", result[^1]);
        Assert.DoesNotContain(result, r => r.Contains("Apps}}"));
    }

    [Fact]
    public void Check_explains_what_is_wrong_with_a_template()
    {
        var problems = WordTemplate.Check(Template(P("{{Package.Nmae}}") + P("{{Install.Title}}") + P("{{#Apps}}")));
        Assert.Contains(problems, p => p.Contains("{{Package.Nmae}}"));
        Assert.Contains(problems, p => p.Contains("{{Install.Title}} belongs between"));
        Assert.Contains(problems, p => p.Contains("has no {{/Apps}}"));
        Assert.Contains("no fields", Assert.Single(WordTemplate.Check(Template(P("Hello")))));
        Assert.Throws<InvalidDataException>(() => WordTemplate.Check(Encoding.UTF8.GetBytes("no zip")));
        Assert.Throws<InvalidDataException>(() => WordTemplate.Check(Template(P("{{Package.Name}}"), macro: true)));
        Assert.Throws<InvalidDataException>(() => WordTemplate.Read("template.docm"));
    }

    [Fact]
    public void A_dotx_becomes_an_ordinary_document()
    {
        var result = WordTemplate.Fill(Template(P("{{Package.Name}}"), "template"), Data());
        using var zip = new ZipArchive(new MemoryStream(result));
        using var reader = new StreamReader(zip.GetEntry("[Content_Types].xml")!.Open());
        var types = reader.ReadToEnd();
        Assert.Contains("document.main+xml", types);
        Assert.DoesNotContain("template.main+xml", types);
    }
}
