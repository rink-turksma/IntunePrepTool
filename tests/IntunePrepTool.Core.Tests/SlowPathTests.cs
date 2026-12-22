using System.Diagnostics;
using System.IO.Pipes;
using IntunePrepTool.Core.Building;

namespace IntunePrepTool.Core.Tests;

/// <summary>Lost connections, calls that hang and clean-up that can't be done yet.</summary>
public sealed class SlowPathTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-slow-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Lines : List<string>, IProgress<string>
    {
        public void Report(string value) => Add(value);
    }

    private static IOException Lost(int code = 64) => new("The network name is no longer available.", unchecked((int)0x80070000 | code));

    [Fact]
    public void A_lost_connection_is_retried_after_removing_the_partial_file()
    {
        var log = new Lines();
        var steps = new List<string>();
        new SourceCopy(default, log).Retry(() =>
        {
            steps.Add("copy");
            if (steps.Count < 5) throw Lost();
        }, () => steps.Add("discard"), "setup.exe", TimeSpan.Zero);
        Assert.Equal(["copy", "discard", "copy", "discard", "copy"], steps);
        Assert.Contains(log, l => l.Contains("setup.exe") && l.Contains("3 of 3"));
    }

    [Fact]
    public void Retrying_ends_with_an_explanation_and_ignores_other_errors()
    {
        var calls = 0;
        var copy = new SourceCopy(default, null);
        var error = Assert.Throws<IOException>(() => copy.Retry(() => { calls++; throw Lost(59); }, () => throw Lost(), "a", TimeSpan.Zero));
        Assert.Equal(3, calls);
        Assert.Contains("VPN", error.Message);
        calls = 0;
        Assert.Throws<IOException>(() => copy.Retry(() => { calls++; throw new IOException("Disk full", unchecked((int)0x80070070)); }, () => { }, "a", TimeSpan.Zero));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Cancel_ends_the_wait_between_two_attempts()
    {
        using var cancel = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        cancel.CancelAfter(200);
        Assert.Throws<OperationCanceledException>(() => new SourceCopy(cancel.Token, null).Retry(() => throw Lost(), () => { }, "a", TimeSpan.FromMinutes(1)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void Clean_up_waits_until_the_location_is_back()
    {
        var share = Path.Combine(_root, "share");
        var staging = Path.Combine(share, "source", ".import-" + Guid.NewGuid().ToString("N"));
        var log = new Lines();
        SourceCopy.RemoveStaging(staging, log); // the whole location is gone: report, don't throw
        Assert.Contains(staging, Assert.Single(log));

        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "partial.bin"), "x");
        SourceCopy.RemoveLeftovers(Path.Combine(_root, "elsewhere"), default);
        Assert.True(Directory.Exists(staging));

        var input = Path.Combine(_root, "setup.exe");
        File.WriteAllText(input, "x");
        PackageSources.ImportFiles(Path.Combine(share, "source"), [input], default, null);
        Assert.False(Directory.Exists(staging));
        Assert.Equal(["setup.exe"], Directory.GetFileSystemEntries(Path.Combine(share, "source")).Select(Path.GetFileName));
    }

    [Fact]
    public void A_locked_temporary_file_does_not_hide_that_the_import_was_cancelled()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = Path.Combine(_root, "source");
        var input = Path.Combine(_root, "folder");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "a.txt"), "x");
        using (var stream = File.OpenWrite(Path.Combine(input, "b.bin"))) stream.SetLength(8 * 1024 * 1024);
        using var cancel = new CancellationTokenSource();
        FileStream? locked = null;
        var log = new List<string>();
        try
        {
            Assert.Throws<OperationCanceledException>(() => PackageSources.ImportFiles(source, [input], cancel.Token, new Callback(line =>
            {
                log.Add(line);
                if (locked != null || !line.Contains("b.bin")) return;
                locked = new FileStream(Directory.GetFiles(source, "a.txt", SearchOption.AllDirectories).Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
                cancel.Cancel();
            })));
            Assert.NotNull(locked);
            Assert.Contains(log, l => l.Contains("could not be removed yet"));
        }
        finally { locked?.Dispose(); }
        PackageSources.ImportFiles(source, [input], default, null);
        Assert.Equal(["folder"], Directory.GetFileSystemEntries(source).Select(Path.GetFileName));
    }

    private sealed class Callback(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public void Cancel_aborts_a_read_that_never_answers_and_nothing_after_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = "ipt-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        client.Connect(5000);
        server.WaitForConnection();
        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(300);
        var watch = Stopwatch.StartNew();
        Assert.Throws<OperationCanceledException>(() => BlockingIo.Run(() => client.Read(new byte[1]), cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");

        // Clean-up on the same thread must not be aborted afterwards.
        for (var i = 0; i < 200; i++)
        {
            var file = Path.Combine(_root, "after.txt");
            File.WriteAllText(file, "x");
            File.Delete(file);
            Thread.Sleep(1);
        }
    }

    [Fact]
    public void Cancel_does_not_wait_for_an_unreachable_share()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(500);
        var watch = Stopwatch.StartNew();
        // 192.0.2.0/24 is reserved for documentation, so nothing answers. A PC can also refuse the address at once.
        try { Assert.False(BlockingIo.Run(() => File.Exists(@"\\192.0.2.1\packages\setup.exe"), cancel.Token)); }
        catch (OperationCanceledException) { }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"Took {watch.Elapsed}");
    }
}
