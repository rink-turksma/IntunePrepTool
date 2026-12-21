using System.Text;
using System.Text.RegularExpressions;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

public static class WingetRemediation
{
    public static string Generate(string id, InstallContext context, bool remediate)
    {
        if (!Enum.IsDefined(context) || new WingetComponent { Context = context, PackageId = id }.Validate().Any())
            throw new InvalidOperationException("Enter a valid WinGet ID and scope.");
        var script = new ScriptBuilder().Line("$ErrorActionPreference = 'Stop'");
        PackageManagerScriptWriter.ResolveWinget(script, context);
        var scope = context == InstallContext.System ? "machine" : "user";
        script.Line("if (-not $manager) { Write-Output 'WinGet is unavailable'; exit 2 }")
            .Line($"$options = @('--id', {ScriptBuilder.Quote(id)}, '--exact', '--scope', '{scope}', '--source', 'winget', '--disable-interactivity')")
            .Line("$listing = @(& $manager list --upgrade-available @options)")
            .Line("$code = $LASTEXITCODE")
            .Line("if ($code -in @(-1978335212, -1978335189)) { Write-Output 'No applicable update'; exit 0 }")
            .Line("if ($code -ne 0) { Write-Output \"WinGet query failed ($code)\"; exit 2 }")
            .Line($"if (-not ($listing -match {ScriptBuilder.Quote(@"(?:^|\s)" + Regex.Escape(id) + @"(?:\s|$)")})) {{ Write-Output 'No matching update'; exit 0 }}");
        if (remediate)
            script.Line("& $manager upgrade --silent @options")
                .Line("if ($LASTEXITCODE -in @(0, 3010, -1978335189)) { exit 0 }")
                .Line("exit $LASTEXITCODE");
        else script.Line($"Write-Output 'Update available for {id}'").Line("exit 1");
        return script.ToString();
    }

    public static string Save(string root, string id, InstallContext context)
    {
        var detection = Generate(id, context, false);
        var remediation = Generate(id, context, true);
        var output = Path.Combine(root, $"WinGet-{id}-{context}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        if (Directory.Exists(output)) throw new IOException("Output folder already exists.");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "detection.ps1"), detection, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(output, "remediate.ps1"), remediation, new UTF8Encoding(false));
        return output;
    }
}
