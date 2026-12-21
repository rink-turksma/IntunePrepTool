using System.Security.Cryptography;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Building;

public sealed class PackageTestRunner
{
    private readonly string _scriptPath;
    private readonly string _hash;

    public PackageTestRunner(string scriptPath)
    {
        _scriptPath = Path.GetFullPath(scriptPath);
        var bytes = File.ReadAllBytes(_scriptPath);
        _hash = Convert.ToHexString(SHA256.HashData(bytes));
        using var reader = new StreamReader(new MemoryStream(bytes));
        Preview = reader.ReadToEnd();
    }

    public string Preview { get; }

    public Task<PowerShellResult> RunAsync(bool elevated, IProgress<string>? output = null)
    {
        // Invoke the actual file so $PSScriptRoot resolves to the staged MSI/MST/MSP files.
        // Keep a read lock between verifying the preview and finishing the script.
        var path = System.Text.RegularExpressions.Regex.Replace(_scriptPath, "['\u2018\u2019\u201A\u201B]", "$0$0");
        var command = $$"""
            $file = '{{path}}'
            $stream = [System.IO.File]::OpenRead($file)
            try {
                $sha = [Security.Cryptography.SHA256]::Create()
                try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
                finally { $sha.Dispose() }
                if ($actual -ne '{{_hash}}') {
                    throw 'Script changed after preview. Close this window and start a new test.'
                }
                Set-Location -LiteralPath ([IO.Path]::GetDirectoryName($file))
                $global:LASTEXITCODE = 0
                & $file
                exit $LASTEXITCODE
            } finally { $stream.Dispose() }
            """;
        return new PowerShellRunner().RunAsync(command, elevated, output);
    }

    public static string Describe(PowerShellResult result) => result.Cancelled ? "Administrator approval declined." :
        result.ExitCode switch
        {
            0 => "Completed successfully (0).",
            3010 => "Completed. Restart required (3010).",
            1641 => "Restart initiated (1641). Check remaining actions.",
            1603 => "Installation failed (1603). Check the MSI log.",
            1618 => "Another installation is running (1618).",
            _ => $"Failed with exit code {result.ExitCode}."
        };
}
