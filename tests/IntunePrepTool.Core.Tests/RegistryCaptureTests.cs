using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using Kind = Microsoft.Win32.RegistryValueKind;
using IntunePrepTool.Core.Building;

namespace IntunePrepTool.Core.Tests;

public sealed class RegistryCaptureTests
{
    private const string Key = @"HKEY_CURRENT_USER\Software\Demo";

    [Fact]
    public void Direct_transfer_validates_target_and_preserves_phase_and_deletions()
    {
        var target = new AppTarget(InstallContext.User, PackageArchitecture.X86);
        var snapshot = RegistryCapture.Compare([new(Key, "Old", "\"old\"")], [new(Key, "New", "dword:00000005")]);
        var install = RegistryCapture.ToEntries(snapshot.Take(1), target, target, false);
        Assert.False(Assert.Single(install).OnUninstall);
        Assert.Equal("5", install[0].Value);
        var uninstall = RegistryCapture.ToEntries(snapshot, target, target, true);
        Assert.All(uninstall, e => Assert.True(e.OnUninstall));
        Assert.Equal(RegistryAction.RemoveValue, uninstall[1].Action);
        var otherView = target with { Architecture = PackageArchitecture.X64 };
        var otherHive = target with { Context = InstallContext.System };
        Assert.Throws<InvalidOperationException>(() => RegistryCapture.ToEntries(snapshot, target, otherView, false));
        Assert.Throws<InvalidDataException>(() => RegistryCapture.ToEntries(snapshot, otherHive, otherHive, false));
        Assert.Throws<InvalidDataException>(() => RegistryCapture.ToEntries([], target, target, false));
    }

    [Fact]
    public void Capture_survives_save_reopen_and_generation_for_each_phase()
    {
        var folder = Directory.CreateTempSubdirectory("ipt-registry-project-");
        try
        {
            var project = new PackageProject { Name = "Reader", ContextMode = PackageContextMode.User };
            var target = project.Targets.Single();
            var action = (RegistryComponent)project.AddComponent(ComponentKind.Registry, target);
            var changes = RegistryCapture.Compare([new(Key, "OldValue", "\"old\"")], [new(Key, "NewValue", "\"new\"")]);
            action.Entries.AddRange(RegistryCapture.ToEntries(changes.Take(1), target, target, false));
            action.Entries.AddRange(RegistryCapture.ToEntries(changes.Skip(1), target, target, true));
            var path = Path.Combine(folder.FullName, "Reader.iptpkg");
            PackageProjectSerializer.Save(project, path);
            var reopened = PackageProjectSerializer.Load(path);
            var scripts = new ScriptGenerator().Generate(reopened, reopened.GetWin32Apps().Single(), folder.FullName);
            var install = File.ReadAllText(scripts.InstallScript);
            var uninstall = File.ReadAllText(scripts.UninstallScript);
            var detection = File.ReadAllText(scripts.DetectionScript);
            Assert.Contains("CurrentUser", install);
            Assert.Contains("NewValue", install);
            Assert.DoesNotContain("OldValue", install);
            Assert.Contains("OldValue", uninstall);
            Assert.Contains("DeleteValue", uninstall);
            Assert.DoesNotContain("NewValue", uninstall);
            Assert.Contains("NewValue", detection);
            Assert.DoesNotContain("OldValue", detection);
            Assert.Empty(folder.EnumerateFiles("*.reg", SearchOption.AllDirectories));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Changes_roundtrip_and_removals_are_optional()
    {
        CapturedValue[] before = [new(Key, "Old", "\"old\""), new(Key, "KEEP", "\"ok\""), new(Key, "", "dword:00000000")];
        CapturedValue[] after = [new(Key.ToLowerInvariant(), "keep", "\"ok\""), new(Key, "", "dword:00000001"),
            new(Key + @"\Sub", "A\"B", "\"C:\\\\Demo\"")];
        var changes = RegistryCapture.Compare(before, after);
        Assert.Equal(["Changed", "Added", "Removed"], changes.Select(c => c.Kind));
        var selected = RegistryCapture.Export(changes.Where(c => c.After != null).Select(c => c.ExportValue));
        var entries = RegistryImport.Parse(selected, InstallContext.User, false);
        Assert.Equal(2, entries.Count);
        Assert.Equal("1", entries[0].Value);
        Assert.Equal("A\"B", entries[1].ValueName);
        Assert.Equal(@"C:\Demo", entries[1].Value);
        var all = RegistryCapture.Export(changes.Select(c => c.ExportValue));
        Assert.Contains(RegistryImport.Parse(all, InstallContext.User, false), e => e.Action == RegistryAction.RemoveValue && e.ValueName == "Old");
        Assert.Throws<InvalidDataException>(() => RegistryImport.Parse(all, InstallContext.System, false));
    }

    [Fact]
    public void Registry_types_survive_export_and_import()
    {
        if (!OperatingSystem.IsWindows()) return;
        var binary = Enumerable.Range(0, 256).Select(n => (byte)n).ToArray();
        (Kind Type, object Value)[] cases = [(Kind.String, "één\r\ntwee"), (Kind.ExpandString, @"%TEMP%\x"),
            (Kind.Binary, binary), (Kind.MultiString, new[] {"een", "twee"}), (Kind.DWord, -1), (Kind.QWord, -1L), (Kind.Binary, Array.Empty<byte>())];
        var values = new List<CapturedValue>();
        foreach (var item in cases) values.Add(new(Key, values.Count.ToString(), RegistryCapture.Encode(item.Type, item.Value)));
        var rows = RegistryImport.Parse(RegistryCapture.Export(values), InstallContext.User, false);
        Assert.Equal(["één\r\ntwee", @"%TEMP%\x", Convert.ToHexString(binary), "een\r\ntwee", "4294967295", "18446744073709551615", ""],
            rows.Select(r => r.Value));
    }

    [Fact]
    public void Capture_accepts_missing_application_branch_but_refuses_hive_root()
    {
        if (!OperatingSystem.IsWindows()) return;
        var hive = Microsoft.Win32.RegistryHive.CurrentUser;
        var view = Microsoft.Win32.RegistryView.Default;
        Assert.Empty(RegistryCapture.Read(hive, view, @"Software\IptMissing_" + Guid.NewGuid().ToString("N"), default));
        Assert.Throws<ArgumentException>(() =>
        {
            if (OperatingSystem.IsWindows()) RegistryCapture.Read(hive, view, "Software", default);
        });
    }
}
