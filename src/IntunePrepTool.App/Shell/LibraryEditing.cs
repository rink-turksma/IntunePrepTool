using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Shell;

/// <summary>The editing session of this window. Keeps it alive in the background and tells the screens when something changes.</summary>
internal sealed class LibraryEditing : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private readonly Func<LibraryLocation, LibraryWriter> _acquire;
    private readonly Func<LibraryLocation, LibraryHolder?> _holder;
    private readonly Func<LibraryLocation, LibraryHolder?, string, LibraryWriter> _takeOver;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly System.Threading.Timer _timer;
    private volatile LibraryWriter? _writer;
    private int _beating;

    public LibraryEditing(Func<LibraryLocation, LibraryWriter>? acquire = null, Func<LibraryLocation, LibraryHolder?>? holder = null,
        Func<LibraryLocation, LibraryHolder?, string, LibraryWriter>? takeOver = null)
    {
        _takeOver = takeOver ?? LibraryWriter.TakeOver;
        _acquire = acquire ?? (library => LibraryWriter.Acquire(library));
        _holder = holder ?? LibraryWriter.Current;
        _timer = new(_ => Beat(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>On the UI thread, after the state of the session changed.</summary>
    public event Action? Changed;

    /// <summary>The session of this window for this library, also when it is lost or disconnected.</summary>
    public LibraryWriter? For(LibraryLocation? library) => _writer is { } w && w.LibraryId == library?.LibraryId ? w : null;

    public bool CanSave(LibraryLocation? library) => For(library)?.State == WriterState.Active;

    /// <summary>Someone else's session. Reads the library: not on the UI thread.</summary>
    public LibraryHolder? Other(LibraryLocation library) => CanSave(library) ? null : _holder(library);

    /// <summary>Not on the UI thread.</summary>
    public void Start(LibraryLocation library) => Start(() => _acquire(library));

    /// <summary>Not on the UI thread. Only after the user confirmed it and gave a reason.</summary>
    public void TakeOver(LibraryLocation library, LibraryHolder? seen, string reason) => Start(() => _takeOver(library, seen, reason));

    private void Start(Func<LibraryWriter> begin)
    {
        Stop();
        _writer = begin();
        _timer.Change(Interval, Interval);
        Notify();
    }

    /// <summary>Not on the UI thread. False: the library did not respond, see <see cref="LibraryWriter.Release"/>.</summary>
    public bool Stop()
    {
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var writer = Interlocked.Exchange(ref _writer, null);
        if (writer is null) return true;
        var ended = writer.Release();
        Notify();
        return ended;
    }

    internal void Beat()
    {
        if (_writer is not { } writer || Interlocked.Exchange(ref _beating, 1) == 1) return;
        try
        {
            var before = writer.State;
            if (writer.Beat() != before) Notify();
        }
        finally { Volatile.Write(ref _beating, 0); }
    }

    private void Notify()
    {
        if (_ui is null) Changed?.Invoke();
        else _ui.Post(_ => Changed?.Invoke(), null);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _writer?.Release();
        _writer = null;
    }
}
