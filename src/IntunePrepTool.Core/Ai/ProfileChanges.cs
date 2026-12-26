using System.Text;

namespace IntunePrepTool.Core.Ai;

/// <summary>Optimistic edits with an in-memory undo copy. Never persist a backup of a client's secrets.</summary>
internal sealed class ProfileChanges
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, byte[]?> _original = [];
    private readonly Dictionary<string, byte[]?> _pending = [];

    public string? Read(string path)
    {
        if (!_original.TryGetValue(path, out var bytes))
            _original[path] = bytes = Load(path);
        if (bytes is null) return null;
        return Utf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes);
    }

    public void Set(string path, string? content)
    {
        if (Read(path) == content) return;
        byte[]? bytes = content is null ? null : Utf8.GetBytes(content);
        if (bytes is not null && _original[path].AsSpan().StartsWith(Encoding.UTF8.Preamble))
            bytes = [.. Encoding.UTF8.Preamble, .. bytes];
        _pending[path] = bytes;
    }

    public void Commit()
    {
        if (_pending.Count == 0) return;
        var completed = new Stack<string>();
        try
        {
            foreach (var (path, original) in _original) Check(path, original);
            foreach (var (path, replacement) in _pending)
            {
                Write(path, _original[path], replacement);
                completed.Push(path);
            }
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var path in completed)
            {
                try { Write(path, _pending[path], _original[path]); }
                catch (Exception undo) { errors.Add(undo); }
            }
            if (errors.Count > 1) throw new AggregateException("Check the AI settings. Rollback was incomplete.", errors);
            throw;
        }
    }

    private static byte[]? Load(string path)
    {
        try
        {
            var parents = new Stack<string>();
            for (var dir = new FileInfo(path).Directory; dir is not null; dir = dir.Parent)
                parents.Push(dir.FullName);
            foreach (var parent in parents)
                if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Linked profile folders are not supported.");
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked profile files are not supported.");
            using var stream = File.OpenRead(path);
            if (stream.Length > 16 * 1024 * 1024) throw new IOException("Profile file exceeds 16 MiB.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void Check(string path, byte[]? expected)
    {
        var current = Load(path);
        if ((current is null) != (expected is null) || !current.AsSpan().SequenceEqual(expected))
            throw new IOException("AI configuration changed during the operation. Refresh and retry.");
    }

    private static void Write(string path, byte[]? expected, byte[]? replacement)
    {
        if (replacement is null)
        {
            Check(path, expected);
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Check(path, expected);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options)) stream.Write(replacement);
            Check(path, expected);
            if (expected is null) File.Move(temp, path);
            else File.Replace(temp, path, null);
        }
        finally { File.Delete(temp); }
    }
}
