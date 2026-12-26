using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Packaging;

/// <summary>The version information of an EXE and the technology it was made with. The EXE is only read, never started.</summary>
public sealed record ExeMetadata(string Name, string Version, string Publisher, string? InstallerType)
{
    public static ExeMetadata Read(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        var version = new[] { info.ProductVersion, info.FileVersion }
            .Select(v => Regex.Match(v ?? "", @"\d+(\.\d+)*", RegexOptions.CultureInvariant)).FirstOrDefault(m => m.Success && m.Value.Any(c => c is not ('0' or '.')))?.Value ?? "";
        using var stream = File.OpenRead(path);
        return new((info.ProductName ?? "").Trim(), version, (info.CompanyName ?? "").Trim(), Technology(stream));
    }

    /// <summary>The names that WinGet uses, for <see cref="WingetManifest.InstallArguments"/>. Null when it is something else.</summary>
    internal static string? Technology(Stream exe)
    {
        // The markers are in the program part, before the files that the installer carries.
        var bytes = new byte[Math.Min(exe.Length, 8 * 1024 * 1024)];
        var data = bytes.AsSpan(0, exe.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
        if (!data.StartsWith("MZ"u8)) throw new InvalidDataException("This is not a Windows program.");
        if (data.IndexOf(".wixburn"u8) is >= 0 and < 4096) return "burn";
        if (data.IndexOf("Nullsoft.NSIS"u8) >= 0) return "nullsoft";
        if (data.IndexOf("JR.Inno.Setup"u8) >= 0 || data.IndexOf("Inno Setup Setup Data"u8) >= 0) return "inno";
        return null;
    }
}
