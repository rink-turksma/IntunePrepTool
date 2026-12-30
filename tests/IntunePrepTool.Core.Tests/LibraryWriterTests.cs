using System.Text.Json.Nodes;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

/// <summary>Two PCs are two folders for the local record. The library is a local folder; see the last test for real SMB.</summary>
public sealed class LibraryWriterTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library writer ");
    private readonly LibraryLocation _library;
    private readonly string _pc1, _pc2;
    private string State => Path.Combine(_library.Folder, "writer.json");

    public LibraryWriterTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
        _pc1 = _temp.CreateSubdirectory("PC1").FullName;
        _pc2 = _temp.CreateSubdirectory("PC2").FullName;
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Package(string name, string folder = "Packages")
    {
        var project = new PackageProject { Name = name, Version = "1.0" };
        ((PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, InstallContext.System)).SetCode(false, "Write-Output 'demo'");
        var file = Path.Combine(_temp.CreateSubdirectory(folder).FullName, name + ".iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private long Revision => LibraryStore.Open(_library.Folder).Revision;
    private static LibraryError Error(Action action) => Assert.Throws<LibraryStorageException>(action).Error;

    [Fact]
    public void Only_the_holder_can_save_whatever_the_package_is()
    {
        Assert.Null(LibraryWriter.Current(_library));
        using var first = LibraryWriter.Acquire(_library, _pc1);
        var holder = LibraryWriter.Current(_library)!;
        Assert.Equal((Environment.UserName, Environment.MachineName), (holder.User, holder.Computer));

        // The same user name gives no access: not on another PC, and not in another window here.
        Assert.Contains(Environment.UserName, Assert.Throws<LibraryStorageException>(() => LibraryWriter.Acquire(_library, _pc2)).Message);
        Assert.Equal(LibraryError.Busy, Error(() => LibraryWriter.Acquire(_library, _pc1)));
        Assert.Equal(LibraryError.Busy, Error(() => LibraryPackages.Add(_library, Package("Without session"), null)));
        LibraryPackages.Add(_library, Package("Mine"), null, writer: first);
        Assert.Equal(1, Revision);

        Assert.True(first.Release());
        Assert.Null(LibraryWriter.Current(_library));
        Assert.Equal(LibraryError.NotWriter, Error(() => LibraryPackages.Add(_library, Package("Too late"), null, writer: first)));
        using var second = LibraryWriter.Acquire(_library, _pc2);
        Assert.Equal(2, second.Generation);
        LibraryPackages.Add(_library, Package("Theirs"), null, writer: second);
        Assert.Equal(2, Revision);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_library.Folder, "versions")).Length);
    }

    [Fact]
    public void A_share_needs_a_session_for_the_same_library()
    {
        var share = _library with { Mode = LibraryMode.NetworkShare };
        Assert.Equal(LibraryError.ReadOnly, Error(() => LibraryPackages.Add(share, Package("App"), null)));
        var other = _temp.CreateSubdirectory("Other").FullName;
        using var writer = LibraryWriter.Acquire(new(other, LibraryStore.CreateLocal(other).LibraryId, LibraryMode.Local), _pc1);
        Assert.Equal(LibraryError.ReadOnly, Error(() => LibraryPackages.Add(share, Package("App"), null, writer: writer)));
        Assert.Equal(LibraryError.NotWriter, Error(() => LibraryPackages.Add(_library, Package("App"), null, writer: writer)));
        Assert.Equal(0, Revision);
    }

    [Fact]
    public void A_crashed_session_can_only_be_taken_back_on_the_same_pc()
    {
        var crashed = LibraryWriter.Acquire(_library, _pc1);
        Crash(crashed);
        Assert.Equal(LibraryError.Busy, Error(() => LibraryWriter.Acquire(_library, _pc2)));
        using var again = LibraryWriter.Acquire(_library, _pc1);
        Assert.Equal(2, again.Generation);
        // Should the old process still run after all, then it cannot save or beat any more.
        Assert.Equal(LibraryError.NotWriter, Error(() => LibraryPackages.Add(_library, Package("App"), null, writer: crashed)));
        Assert.Equal(WriterState.Lost, crashed.Beat());
        Assert.Equal(WriterState.Active, again.Beat());
        crashed.Release();
        Assert.NotNull(LibraryWriter.Current(_library));
        LibraryPackages.Add(_library, Package("App"), null, writer: again);
    }

    /// <summary>What Windows does when a process ends: only the open file is closed.</summary>
    private static void Crash(LibraryWriter writer) =>
        ((FileStream)typeof(LibraryWriter).GetField("_alive", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(writer)!).Dispose();

    [Fact]
    public void A_lost_connection_pauses_saving_and_recovers()
    {
        using var writer = LibraryWriter.Acquire(_library, _pc1);
        var since = LibraryWriter.Current(_library)!;
        var away = _library.Folder + " away";
        Directory.Move(_library.Folder, away);
        Assert.Equal(WriterState.Disconnected, writer.Beat());
        Assert.Equal(LibraryError.Unavailable, Error(() => LibraryPackages.Add(_library, Package("App"), null, writer: writer)));
        Directory.Move(away, _library.Folder);
        Thread.Sleep(20);
        Assert.Equal(WriterState.Active, writer.Beat());
        var now = LibraryWriter.Current(_library)!;
        Assert.Equal(since.SinceUtc, now.SinceUtc);
        Assert.True(now.SeenUtc > since.SeenUtc);
        LibraryPackages.Add(_library, Package("App"), null, writer: writer);

        // Released while the share is away: this PC can still close it later, another PC cannot.
        Directory.Move(_library.Folder, away);
        Assert.False(writer.Release());
        Directory.Move(away, _library.Folder);
        Assert.Equal(LibraryError.Busy, Error(() => LibraryWriter.Acquire(_library, _pc2)));
        using var again = LibraryWriter.Acquire(_library, _pc1);
        Assert.Equal(WriterState.Active, again.State);
    }

    [Fact]
    public void A_replaced_session_ends_during_a_save_without_a_trace()
    {
        using var writer = LibraryWriter.Acquire(_library, _pc1);
        var replace = new Replace(() =>
        {
            var state = JsonNode.Parse(File.ReadAllText(State))!;
            state["generation"] = 2;
            state["sessionId"] = Guid.NewGuid();
            File.WriteAllText(State, state.ToJsonString());
        });
        Assert.Equal(LibraryError.NotWriter, Error(() => LibraryPackages.Add(_library, Package("App"), null, default, replace, writer: writer)));
        Assert.Equal(WriterState.Lost, writer.State);
        Assert.Equal(0, Revision);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_library.Folder, "versions")));
    }

    private sealed class Replace(Action action) : IProgress<string>
    {
        public void Report(string value) { if (value.StartsWith("Checking")) action(); }
    }

    [Fact]
    public void An_unreadable_holder_blocks_every_change()
    {
        File.WriteAllText(State, "{ damaged");
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryWriter.Acquire(_library, _pc1)));
        Assert.Equal(LibraryError.InvalidData, Error(() => LibraryPackages.Add(_library, Package("App"), null)));
        Assert.Equal(0, Revision);
        // The local lock was given back.
        File.Delete(State);
        LibraryWriter.Acquire(_library, _pc1).Dispose();
    }

    [Fact]
    public void Of_many_simultaneous_requests_one_wins()
    {
        var winners = new System.Collections.Concurrent.ConcurrentBag<LibraryWriter>();
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 12 }, i =>
        {
            try { winners.Add(LibraryWriter.Acquire(_library, Path.Combine(_temp.FullName, "PC " + i))); }
            catch (LibraryStorageException ex) when (ex.Error == LibraryError.Busy) { }
        });
        using var winner = Assert.Single(winners);
        Assert.Equal((1L, WriterState.Active), (winner.Generation, winner.Beat()));
    }

    /// <summary>
    /// The same rules over real SMB, through the administrative share of this PC. Only where that is available, such as the build
    /// server, or with IPT_TEST_SHARE = an empty folder on a test share.
    /// </summary>
    [Fact]
    public void Works_over_a_real_network_share()
    {
        if (!OperatingSystem.IsWindows()) return;
        var parent = Environment.GetEnvironmentVariable("IPT_TEST_SHARE");
        if (string.IsNullOrEmpty(parent)) parent = @"\\localhost\" + _temp.FullName.Replace(":", "$");
        if (!Directory.Exists(parent)) return;
        var folder = Directory.CreateDirectory(Path.Combine(parent, "SMB " + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var share = new LibraryLocation(folder, LibraryStore.Create(folder, LibraryMode.NetworkShare).LibraryId, LibraryMode.NetworkShare);
            Assert.Equal(LibraryError.ReadOnly, Error(() => LibraryPackages.Add(share, Package("App"), null)));
            using (var writer = LibraryWriter.Acquire(share, _pc1))
            {
                Assert.Equal(LibraryError.Busy, Error(() => LibraryWriter.Acquire(share, _pc2)));
                Parallel.Invoke(
                    () => { for (var i = 0; i < 20; i++) Assert.Equal(WriterState.Active, writer.Beat()); },
                    () => { for (var i = 0; i < 40; i++) LibraryStore.Open(folder, share.LibraryId, LibraryMode.NetworkShare); },
                    () => LibraryPackages.Add(share, Package("App"), null, writer: writer));
            }
            using var second = LibraryWriter.Acquire(share, _pc2);
            var added = LibraryPackages.Add(share, Package("Other"), "Contoso", writer: second);
            var library = LibraryStore.Open(folder, share.LibraryId, LibraryMode.NetworkShare);
            Assert.Equal(2, library.Revision);
            Assert.Equal("Other", LibraryPackages.Read(library, added.VersionId, verify: true).Name);
            Console.WriteLine($"Library writer checked over SMB: {parent}");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
