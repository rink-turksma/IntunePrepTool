using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace IntunePrepTool.Core.Packaging;

public enum CatalogSource { Winget, Store, Chocolatey }
public sealed record CatalogItem(string Name, string Id, string Version);
public sealed record CatalogResult(IReadOnlyList<CatalogItem> Items, string Output, int ExitCode);

public static class PackageSearch
{
    private static readonly Regex Id = new(@"\A[A-Za-z0-9][A-Za-z0-9._+-]*\z", RegexOptions.CultureInvariant);

    internal static string StoreQuery(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url)) return text;
        if (url.Scheme == "https" && url.Host is "apps.microsoft.com" or "www.microsoft.com")
        {
            var product = url.AbsolutePath.TrimEnd('/').Split('/').Last();
            if (Regex.IsMatch(product, "^[a-zA-Z0-9]{10,16}$")) return product;
        }
        throw new ArgumentException("Enter a Microsoft Store product URL or product ID.");
    }

    internal static ProcessStartInfo Command(CatalogSource source, string query, bool versions)
    {
        query = query.Trim();
        if (source == CatalogSource.Store) query = StoreQuery(query);
        if (query.Length is 0 or > 160 || !char.IsLetterOrDigit(query[0]) ||
            query.Any(c => !char.IsLetterOrDigit(c) && !" ._+-".Contains(c)) || versions && !Id.IsMatch(query))
            throw new ArgumentException("Enter a product name or package ID starting with a letter or number.");
        bool choco = source == CatalogSource.Chocolatey;
        var path = choco
            ? Path.Combine(Environment.GetEnvironmentVariable("ChocolateyInstall") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey"), "bin", "choco.exe")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        string[] args;
        if (choco)
            args = ["search", query, "--limit-output", "--source=https://community.chocolatey.org/api/v2/",
                .. (versions ? new[] { "--exact", "--all-versions" } : ["--page=0", "--page-size=50"])];
        else
            args = ["search", versions ? "--id" : "--query", query, "--source", source == CatalogSource.Store ? "msstore" : "winget",
                "--disable-interactivity", .. (versions ? new[] { "--exact", "--versions" } : ["--count", "50"])];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    internal static ProcessStartInfo DownloadCommand(CatalogSource source, string id, string? version, string directory, bool acceptTerms)
    {
        if (source is not (CatalogSource.Winget or CatalogSource.Store) || !Id.IsMatch(id) ||
            version != null && !Id.IsMatch(version)) throw new ArgumentException("Select a valid WinGet ID and version.");
        var start = Command(source, id, true);
        start.ArgumentList.Clear();
        foreach (var argument in new[] { "download", "--id", id, "--exact", "--source",
            source == CatalogSource.Store ? "msstore" : "winget", "--download-directory", directory, "--disable-interactivity" })
            start.ArgumentList.Add(argument);
        if (source == CatalogSource.Store) start.ArgumentList.Add("--skip-license");
        if (version != null)
        {
            start.ArgumentList.Add("--version");
            start.ArgumentList.Add(version);
        }
        if (acceptTerms)
        {
            start.ArgumentList.Add("--accept-package-agreements");
            start.ArgumentList.Add("--accept-source-agreements");
        }
        return start;
    }

    public static Task<string> DownloadAsync(CatalogSource source, string id, string? version, string root, bool acceptTerms,
        CancellationToken token, IProgress<string> progress) =>
        DownloadAsync(source, id, version, root, acceptTerms, token, progress, ExecuteAsync);

    internal static async Task<string> DownloadAsync(CatalogSource source, string id, string? version, string root, bool acceptTerms,
        CancellationToken token, IProgress<string> progress,
        Func<ProcessStartInfo, TimeSpan, CancellationToken, Task<(string Output, string Errors, int ExitCode)>> run)
    {
        var directory = Path.Combine(Path.GetFullPath(root), $"download-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        var start = DownloadCommand(source, id, version, directory, acceptTerms);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        progress.Report(directory);
        var (output, errors, exitCode) = await run(start, TimeSpan.FromMinutes(30), token).ConfigureAwait(false);
        progress.Report(output + Environment.NewLine + errors);
        if (exitCode != 0) throw new InvalidOperationException($"Download failed. WinGet exit code {exitCode}. See output below.");
        if (!Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Any())
            throw new IOException("WinGet returned no files.");
        return directory;
    }

    public static async Task<CatalogResult> RunAsync(CatalogSource source, string query, bool versions, CancellationToken token)
    {
        var start = Command(source, query, versions);
        var (text, errors, exitCode) = await ExecuteAsync(start, TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
        return new(Parse(source, text, versions ? query : null), (text + Environment.NewLine + errors).Trim(), exitCode);
    }

    private static async Task<(string Output, string Errors, int ExitCode)> ExecuteAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken token)
    {
        if (!File.Exists(start.FileName)) throw new FileNotFoundException($"Open Prerequisites to install {Path.GetFileName(start.FileName)}.");
        token.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the package manager.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var errors = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return (await output.ConfigureAwait(false), await errors.ConfigureAwait(false), process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            if (!token.IsCancellationRequested) throw new TimeoutException($"Operation timed out after {timeout}.");
            throw;
        }
    }

    internal static List<CatalogItem> Parse(CatalogSource source, string output, string? versionId)
    {
        List<CatalogItem> rows = [];
        var lines = Regex.Replace(output, @"\x1B\[[0-9;?]*[a-zA-Z]", "").ReplaceLineEndings("\n").Split('\n');
        if (source == CatalogSource.Chocolatey)
        {
            foreach (var line in lines)
            {
                var parts = line.Trim().Split('|');
                if (parts.Length == 2 && Id.IsMatch(parts[0]) && Id.IsMatch(parts[1]))
                    rows.Add(new(parts[0], parts[0], parts[1]));
            }
            return rows;
        }

        // WinGet localizes the column titles. Use their offsets above the separator.
        int separator = Array.FindIndex(lines, line => line.Length >= 3 && line.All(c => c == '-'));
        if (separator <= 0) return rows;
        var columns = Regex.Matches(lines[separator - 1], @"\S+");
        foreach (var line in lines.Skip(separator + 1))
        {
            if (versionId != null)
            {
                if (Id.IsMatch(line.Trim())) rows.Add(new(versionId, versionId, line.Trim()));
                continue;
            }
            if (columns.Count < 3 || line.Length <= columns[2].Index || line.StartsWith('<')) continue;
            var name = line[..columns[1].Index].Trim();
            var id = line[columns[1].Index..columns[2].Index].Trim();
            var version = line[columns[2].Index..].Trim().Split(' ')[0];
            if (name.Length > 0 && Id.IsMatch(id) && version.Length > 0)
                rows.Add(new(name, id, version));
        }
        return rows;
    }
}
