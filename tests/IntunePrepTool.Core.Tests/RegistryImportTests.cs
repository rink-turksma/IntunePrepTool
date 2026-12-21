using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class RegistryImportTests
{
    [Fact]
    public void Reads_registry_editor_unicode_export_without_applying_it()
    {
        const string export = """
            Windows Registry Editor Version 5.00

            [HKEY_CURRENT_USER\Software\Demo]
            @="C:\\Gebruiker\\één"
            "My \"option\""=dword:ffffffff
            "Data"=hex:01,ff,\
              0a
            "Path"=hex(2):25,00,41,00,25,00,00,00
            "List"=hex(7):61,00,00,00,62,00,00,00,00,00
            "Number"=hex(b):01,00,00,00,01,00,00,00
            "Deprecated"=-
            [-HKEY_CURRENT_USER\Software\Old]
            """;
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, export, System.Text.Encoding.Unicode);
            var rows = RegistryImport.Read(file, InstallContext.User, true);
            Assert.Equal(8, rows.Count);
            Assert.All(rows, e => Assert.True(e.OnUninstall));
            Assert.Equal("", rows[0].ValueName);
            Assert.Equal(@"C:\Gebruiker\één", rows[0].Value);
            Assert.Equal("My \"option\"", rows[1].ValueName);
            Assert.Equal("4294967295", rows[1].Value);
            Assert.Equal("01FF0A", rows[2].Value);
            Assert.Equal("%A%", rows[3].Value);
            Assert.Equal("a" + Environment.NewLine + "b", rows[4].Value);
            Assert.Equal("4294967297", rows[5].Value);
            Assert.Equal(RegistryAction.RemoveValue, rows[6].Action);
            Assert.Equal(RegistryAction.RemoveKey, rows[7].Action);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(@"[HKEY_CURRENT_USER\Software\Other]")]
    [InlineData("@=hex:00,gg")]
    [InlineData("@=hex(7):ff")]
    [InlineData("bad data")]
    [InlineData("@=hex:01,\\")]
    public void Rejects_invalid_or_mixed_export_as_a_whole(string tail)
    {
        var prefix = "Windows Registry Editor Version 5.00\n[HKEY_LOCAL_MACHINE\\Software\\Demo]\n@=\"ok\"\n";
        Assert.Throws<InvalidDataException>(() => RegistryImport.Parse(prefix + tail, InstallContext.System, false));
    }
}
