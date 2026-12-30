namespace IntunePrepTool.Core.Library;

/// <summary>Who is editing a library now. The times are those of that PC.</summary>
public sealed record LibraryHolder(string User, string Computer, DateTime SinceUtc, DateTime SeenUtc)
{
    public string Describe() => $"{User} on {Computer} is editing this library since {SinceUtc.ToLocalTime():g}. Last seen {SeenUtc.ToLocalTime():g}.";
}

public enum WriterState
{
    Active,

    /// <summary>The library does not respond. The session may still be valid, so nothing is saved until it does.</summary>
    Disconnected,

    /// <summary>The session was replaced. It never becomes valid again.</summary>
    Lost,
    Released
}

/// <summary>
/// The editing session of a whole library: one at a time, for all windows, users and PCs. The holder is in writer.json next to
/// library.json. Every change of it, and the last step of every save, happens under <see cref="LibraryStore.Lock"/>.
/// </summary>
public sealed class LibraryWriter : IDisposable
{
    private const string FileName = "writer.json";

    /// <summary>The generation rises with every new session, so an old session can never be mistaken for a later one.</summary>
    private sealed record Session(int SchemaVersion, Guid LibraryId, long Generation, Guid? SessionId = null, string? User = null,
        string? Computer = null, DateTime? SinceUtc = null, DateTime? SeenUtc = null);

    /// <summary>Kept on this PC: proves that a session on the share was ours, also after a crash.</summary>
    private sealed record OwnSessions(int SchemaVersion, Guid[] Sessions);

    private const string OwnFile = "session.json";
    private readonly object _gate = new();
    private readonly LibraryLocation _library;
    private readonly string _own;
    private readonly FileStream _alive;
    private readonly Session _session;

    public Guid LibraryId => _library.LibraryId;
    public long Generation => _session.Generation;
    public DateTime SinceUtc => _session.SinceUtc!.Value;
    public WriterState State { get; private set; } = WriterState.Active;

    private LibraryWriter(LibraryLocation library, string own, FileStream alive, Session session) =>
        (_library, _own, _alive, _session) = (library, own, alive, session);

    /// <summary>The current holder, or null. Read-only, also for users without write access.</summary>
    public static LibraryHolder? Current(LibraryLocation library) => LibraryStore.Access(() => Holder(LibraryStore.Root(library.Folder, library.Mode)));

    internal static LibraryHolder? Holder(string root) => Read(root) is { SessionId: not null } s
        ? new(s.User ?? "Someone", s.Computer ?? "another PC", s.SinceUtc ?? default, s.SeenUtc ?? default) : null;

    private static Session? Read(string root)
    {
        try { return LibraryStore.Read<Session>(root, FileName, LibraryError.MissingManifest); }
        catch (LibraryStorageException ex) when (ex.Error == LibraryError.MissingManifest) { return null; }
    }

    /// <summary>Starts editing. Fails with <see cref="LibraryError.Busy"/> when someone else, or another window here, is editing.</summary>
    public static LibraryWriter Acquire(LibraryLocation library) => Acquire(library,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntunePrepTool", "Library"));

    internal static LibraryWriter Acquire(LibraryLocation library, string localRoot) => LibraryStore.Access(() =>
    {
        var root = LibraryStore.Root(library.Folder, library.Mode);
        var own = Directory.CreateDirectory(Path.Combine(localRoot, library.LibraryId.ToString("D"))).FullName;
        // Open for as long as the session lives. Windows closes it when the process ends, whatever the reason.
        FileStream alive;
        try { alive = new FileStream(Path.Combine(own, "session.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1); }
        catch (IOException ex) when (ex is not (DirectoryNotFoundException or PathTooLongException))
        {
            throw new LibraryStorageException(LibraryError.Busy, "Another IntunePrepTool window on this PC is editing this library.", ex);
        }
        try
        {
            using var held = LibraryStore.Lock(root);
            LibraryStore.Open(root, library.LibraryId, library.Mode);
            var current = Read(root);
            if (current != null && (current.LibraryId != library.LibraryId || current.Generation < 0)) throw LibraryStore.InvalidData();
            // Only this PC can know that its previous session has ended: nobody holds session.lock any more.
            var known = OwnIds(own);
            if (current?.SessionId is { } holder && !known.Contains(holder))
                throw new LibraryStorageException(LibraryError.Busy, Holder(root)!.Describe());
            var now = DateTime.UtcNow;
            var session = new Session(LibraryStore.CurrentSchema, library.LibraryId, (current?.Generation ?? 0) + 1, Guid.NewGuid(),
                Environment.UserName, Environment.MachineName, now, now);
            // First here, so that a crash between the two leaves nothing that this PC cannot take back.
            WriteOwn(own, [session.SessionId!.Value, .. known]);
            LibraryStore.StillHeld(held);
            LibraryStore.WriteNew(root, FileName, session, replace: true);
            WriteOwn(own, [session.SessionId!.Value]);
            return new LibraryWriter(library with { Folder = root }, own, alive, session);
        }
        catch
        {
            alive.Dispose();
            throw;
        }
    });

    private static Guid[] OwnIds(string own)
    {
        try { return LibraryStore.Read<OwnSessions>(own, OwnFile, LibraryError.MissingManifest).Sessions ?? []; }
        catch (LibraryStorageException) { return []; } // without proof the session on the share counts as someone else's
    }

    private static void WriteOwn(string own, Guid[] sessions) =>
        LibraryStore.WriteNew(own, OwnFile, new OwnSessions(LibraryStore.CurrentSchema, sessions), replace: true);

    /// <summary>Only under the lock of the library. Throws when this session may not save (any more).</summary>
    internal void Verify(string root)
    {
        lock (_gate)
        {
            if (State == WriterState.Released) throw Ended();
            var current = Read(root);
            if (State != WriterState.Lost && current != null && current.LibraryId == LibraryId && current.SessionId == _session.SessionId &&
                current.Generation == _session.Generation) return;
            State = WriterState.Lost;
        }
        throw Ended();
    }

    private static LibraryStorageException Ended() => new(LibraryError.NotWriter,
        "You are no longer editing this library. Nothing was saved. Refresh, and choose Edit library to continue.");

    /// <summary>Sign of life for other users, and a check of the connection and the session. Never throws for storage problems.</summary>
    public WriterState Beat()
    {
        if (State is WriterState.Lost or WriterState.Released) return State;
        try
        {
            LibraryStore.Access(() =>
            {
                using var held = LibraryStore.Lock(_library.Folder);
                Verify(_library.Folder);
                LibraryStore.StillHeld(held);
                LibraryStore.WriteNew(_library.Folder, FileName, _session with { SeenUtc = DateTime.UtcNow }, replace: true);
                return true;
            });
            Change(WriterState.Active);
        }
        catch (LibraryStorageException ex) when (ex.Error is LibraryError.NotWriter) { }
        catch (LibraryStorageException ex) when (ex.Error is LibraryError.Busy) { } // someone is just reading or saving: the next beat tells
        catch (LibraryStorageException) { Change(WriterState.Disconnected); }
        return State;

        void Change(WriterState state)
        {
            lock (_gate)
                if (State is WriterState.Active or WriterState.Disconnected) State = state;
        }
    }

    /// <summary>Ends the session. False: the library did not respond; this PC closes the session the next time it edits.</summary>
    public bool Release()
    {
        lock (_gate)
        {
            if (State == WriterState.Released) return true;
        }
        var ended = false;
        try
        {
            LibraryStore.Access(() =>
            {
                using var held = LibraryStore.Lock(_library.Folder);
                Verify(_library.Folder);
                LibraryStore.StillHeld(held);
                LibraryStore.WriteNew(_library.Folder, FileName, new Session(LibraryStore.CurrentSchema, LibraryId, _session.Generation), replace: true);
                return true;
            });
            ended = true;
        }
        catch (LibraryStorageException ex) { ended = ex.Error == LibraryError.NotWriter; }
        lock (_gate) State = WriterState.Released;
        if (ended)
            try { File.Delete(Path.Combine(_own, OwnFile)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _alive.Dispose();
        return ended;
    }

    public void Dispose() => Release();
}
