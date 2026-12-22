using IntunePrepTool.Core.Building;

namespace IntunePrepTool.Core.Tests;

public sealed class IntuneWinBuilderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt intunewin ").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Builder_calls_the_content_prep_tool_quietly_and_returns_the_intunewin()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "System x86", "source")).FullName;
        File.WriteAllText(Path.Combine(source, "install.ps1"), "exit 0");
        var output = Path.Combine(_root, "System x86", "output");
        IReadOnlyList<string>? arguments = null;
        var builder = new IntuneWinBuilder(@"C:\Tools\IntuneWinAppUtil.exe", (info, write, _) =>
        {
            arguments = info.ArgumentList.ToList();
            write("INFO   Done!!!");
            File.WriteAllText(Path.Combine(output, "install.intunewin"), "zip");
            return Task.FromResult(0);
        });
        var lines = new List<string>();

        var result = await builder.BuildAsync(source, "install.ps1", output, new SyncProgress(lines.Add));

        Assert.Equal(Path.Combine(output, "install.intunewin"), result);
        Assert.Equal(["-c", source, "-s", "install.ps1", "-o", output, "-q"], arguments);
        Assert.Contains("INFO   Done!!!", lines);
    }

    [Fact]
    public async Task Builder_reports_a_failing_tool_and_a_missing_result()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        File.WriteAllText(Path.Combine(source, "install.ps1"), "exit 0");
        var failing = new IntuneWinBuilder("tool.exe", (_, _, _) => Task.FromResult(1));
        var silent = new IntuneWinBuilder("tool.exe", (_, _, _) => Task.FromResult(0));

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.BuildAsync(source, "install.ps1", Path.Combine(_root, "out1")));
        await Assert.ThrowsAsync<FileNotFoundException>(() => silent.BuildAsync(source, "install.ps1", Path.Combine(_root, "out2")));
        await Assert.ThrowsAsync<FileNotFoundException>(() => silent.BuildAsync(source, "setup.ps1", Path.Combine(_root, "out3")));
    }

    [Fact]
    public async Task Cancelled_or_failed_packaging_leaves_no_partial_archive()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        File.WriteAllText(Path.Combine(source, "install.ps1"), "exit 0");
        var output = Path.Combine(_root, "out");
        var partial = Path.Combine(output, "install.intunewin");
        using var cancel = new CancellationTokenSource();
        var cancelled = new IntuneWinBuilder("tool.exe", (_, _, ct) =>
        {
            File.WriteAllText(partial, "half");
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.BuildAsync(source, "install.ps1", output, null, cancel.Token));
        Assert.False(File.Exists(partial));

        var failing = new IntuneWinBuilder("tool.exe", (_, _, _) =>
        {
            File.WriteAllText(partial, "half");
            return Task.FromResult(1);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.BuildAsync(source, "install.ps1", output));
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public void Size_warnings_only_appear_for_large_packages_or_a_full_disk()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Empty(IntuneWinBuilder.SizeWarnings(10 * gb, 40 * gb));
        Assert.Empty(IntuneWinBuilder.SizeWarnings(1000, 500)); // small package: no noise
        Assert.Contains("30 GB", Assert.Single(IntuneWinBuilder.SizeWarnings(31 * gb, null)));
        Assert.Contains("free on the drive", Assert.Single(IntuneWinBuilder.SizeWarnings(10 * gb, 15 * gb)));
    }

    [Fact]
    public void Tool_is_found_in_the_first_folder_that_has_it()
    {
        var a = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        File.WriteAllText(Path.Combine(b, "IntuneWinAppUtil.exe"), "");
        Assert.Equal(Path.Combine(b, "IntuneWinAppUtil.exe"), IntuneWinBuilder.FindTool(a, null, b));
        Assert.Null(IntuneWinBuilder.FindTool(a));
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
