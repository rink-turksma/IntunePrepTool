using System.Runtime.Versioning;
using System.Text;
using IntunePrepTool.Core.Packaging;
using RegistryEntry = IntunePrepTool.Core.Packaging.Components.RegistryEntry;
using Microsoft.Win32;

namespace IntunePrepTool.Core.Persistence;

public sealed record CapturedValue(string Key, string Name, string Data);

public sealed record RegistryChange(CapturedValue? Before, CapturedValue? After)
{
    public string Kind => Before is null ? "Added" : After is null ? "Removed" : "Changed";
    public CapturedValue ExportValue => After ?? Before! with { Data = "-" };
}

public static class RegistryCapture
{
    // Reuse the .reg importer's type and hive checks without writing a file.
    public static List<RegistryEntry> ToEntries(IEnumerable<RegistryChange> selected, AppTarget captured,
        AppTarget destination, bool uninstall)
    {
        if (captured != destination)
            throw new InvalidOperationException("The selected app must match the captured hive and registry view.");
        var export = Export(selected.Select(change => change.ExportValue));
        return RegistryImport.Parse(export, destination.Context, uninstall);
    }

    public static List<RegistryChange> Compare(IEnumerable<CapturedValue> before, IEnumerable<CapturedValue> after,
        CancellationToken token = default) => new BaselineIndex(before, token).Compare(after, token);

    // Build once before the second scan. Workers may read this index concurrently.
    public sealed class BaselineIndex
    {
        private readonly Dictionary<CapturedValue, int> _positions;
        private readonly IReadOnlyList<CapturedValue> _values;

        public BaselineIndex(IEnumerable<CapturedValue> before, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            _values = before as IReadOnlyList<CapturedValue> ?? before.ToArray();
            _positions = new(_values.Count, IdentityComparer.Instance);
            for (int i = 0; i < _values.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                _positions[_values[i]] = i;
            }
        }

        // Preserve the exact casing in Save after, even though Windows matches names case-insensitively.
        public CapturedValue Reuse(CapturedValue current) =>
            _positions.TryGetValue(current, out int i) && _values[i] == current ? _values[i] : current;

        public List<RegistryChange> Compare(IEnumerable<CapturedValue> after, CancellationToken token = default)
        {
            var seen = new System.Collections.BitArray(_values.Count);
            var changes = new List<RegistryChange>();
            foreach (var value in after)
            {
                token.ThrowIfCancellationRequested();
                if (!_positions.TryGetValue(value, out var i) || seen[i])
                    changes.Add(new(null, value));
                else
                {
                    seen[i] = true;
                    if (_values[i].Data != value.Data) changes.Add(new(_values[i], value));
                }
            }
            foreach (var i in _positions.Values)
            {
                token.ThrowIfCancellationRequested();
                if (!seen[i]) changes.Add(new(_values[i], null));
            }
            return changes;
        }
    }

    private sealed class IdentityComparer : IEqualityComparer<CapturedValue>
    {
        internal static readonly IdentityComparer Instance = new();
        private static readonly StringComparer Text = StringComparer.OrdinalIgnoreCase;
        public bool Equals(CapturedValue? a, CapturedValue? b) => Text.Equals(a?.Key, b?.Key) && Text.Equals(a?.Name, b?.Name);
        public int GetHashCode(CapturedValue value) => HashCode.Combine(Text.GetHashCode(value.Key), Text.GetHashCode(value.Name));
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Export(IEnumerable<CapturedValue> values)
    {
        using var output = new StringWriter();
        WriteExport(output, values, default);
        return output.ToString();
    }

    public static void WriteExport(TextWriter output, IEnumerable<CapturedValue> values, CancellationToken token)
    {
        output.Write("Windows Registry Editor Version 5.00\r\n");
        string? key = null;
        foreach (var value in values)
        {
            token.ThrowIfCancellationRequested();
            if (value.Name.IndexOfAny(['\r','\n']) >= 0 || value.Key.IndexOfAny(['\r','\n']) >= 0)
                throw new InvalidDataException("A key or value name contains a line break.");
            if (!string.Equals(key, value.Key, StringComparison.OrdinalIgnoreCase))
            {
                key = value.Key;
                output.Write($"\r\n[{key}]\r\n");
            }
            output.Write(value.Name == "" ? "@" : Quote(value.Name));
            output.Write('=');
            var data = value.Data;
            var offset = 0;
            if (data.StartsWith("hex", StringComparison.Ordinal))
            {
                while (data.Length - offset > 78)
                {
                    var end = data.LastIndexOf(',', offset + 76);
                    if (end <= offset) break;
                    output.Write(data.AsSpan(offset, end + 1 - offset));
                    output.Write("\\\r\n  ");
                    offset = end + 1;
                }
            }
            output.Write(data.AsSpan(offset));
            output.Write("\r\n");
        }
    }

    [SupportedOSPlatform("windows")]
    public static List<CapturedValue> Read(RegistryHive hive, RegistryView view, string path, CancellationToken token,
        CaptureStats? stats = null, IProgress<string>? progress = null, BaselineIndex? baseline = null)
    {
        stats ??= new();
        path = NormalizePath(hive, path);
        token.ThrowIfCancellationRequested();
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var start = root.OpenSubKey(path, writable: false);
        var values = new List<CapturedValue>();
        static string Share(string text, HashSet<string> common)
        {
            if (common.TryGetValue(text, out var known)) return known;
            if (common.Count < 20_000 && text.Length < 256) common.Add(text);
            return text;
        }
        bool broad = path.Equals("Software", StringComparison.OrdinalIgnoreCase);
        if (start == null) return values;
        int total = 0;
        var branches = new List<string>();
        Visit(start, values, new(StringComparer.Ordinal), 0);
        if (branches.Count == 0) return values;

        // Split below vendor level, so large branches such as Microsoft and Classes share the work.
        // Workers open independent handles. Merge by index to keep the result order reproducible.
        var parts = new List<CapturedValue>?[branches.Count];
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
        try
        {
            Parallel.For(0, branches.Count, options, () => new HashSet<string>(StringComparer.Ordinal),
                (i, _, pool) =>
                {
                    ReadChild(start, branches[i], parts[i] = [], pool, 2);
                    return pool;
                }, _ => { });
        }
        catch (AggregateException ex)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException(ex.Flatten().InnerExceptions[0].Message, ex);
        }
        values.EnsureCapacity(total);
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            values.AddRange(part!);
        }
        return values;

        void ReadChild(RegistryKey parent, string name, List<CapturedValue> output, HashSet<string> pool, int depth)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var child = parent.OpenSubKey(name, false);
                if (child == null) stats.Skip(parent.Name + "\\" + name);
                else Visit(child, output, pool, depth);
            }
            catch (Exception ex) when (CaptureStats.Unavailable(ex)) { stats.Skip(parent.Name + "\\" + name); }
        }

        void Visit(RegistryKey key, List<CapturedValue> output, HashSet<string> pool, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (stats.CountItem() % 1000 == 0)
                progress?.Report($"{stats.Scanned:N0} keys · {Volatile.Read(ref total):N0} values · {stats.Skipped:N0} skipped");
            var keyPath = key.Name;
            foreach (var name in key.GetValueNames())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (broad && data is byte[] { Length: > 131072 })
                    {
                        stats.Skip(keyPath + '\0' + name);
                        continue;
                    }
                    var encoded = Encode(key.GetValueKind(name), data);
                    var current = new CapturedValue(keyPath, Share(name, pool), Share(encoded, pool));
                    output.Add(baseline?.Reuse(current) ?? current);
                }
                catch (Exception ex) when (CaptureStats.Unavailable(ex) || ex is InvalidDataException)
                {
                    stats.Skip(keyPath + '\0' + name);
                    continue;
                }
                var count = Interlocked.Increment(ref total);
                if (count > 4_000_000 || (count % 8192 == 0 &&
                    GC.GetTotalMemory(false) > GC.GetGCMemoryInfo().TotalAvailableMemoryBytes * 0.6))
                    throw new InvalidDataException("This snapshot is too large for memory. Select a smaller registry branch.");
            }
            foreach (var name in key.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                if (broad && depth == 1) branches.Add(keyPath[(start.Name.Length + 1)..] + "\\" + name);
                else ReadChild(key, name, output, pool, depth + 1);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    public static string NormalizePath(RegistryHive hive, string path)
    {
        path = path.Trim().TrimEnd('\\');
        var aliases = hive == RegistryHive.CurrentUser ? new[] { "HKCU", "HKEY_CURRENT_USER" }
            : new[] { "HKLM", "HKEY_LOCAL_MACHINE" };
        foreach (var prefix in aliases)
            if (path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)) { path = path[(prefix.Length + 1)..]; break; }
        if (hive is not (RegistryHive.CurrentUser or RegistryHive.LocalMachine) ||
            !(path.Equals("Software", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase)) ||
            path.Split('\\').Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            throw new ArgumentException(@"Choose Software or a key below it in the selected hive, e.g. Software\Contoso.");
        return path;
    }

    [SupportedOSPlatform("windows")]
    internal static string Encode(RegistryValueKind kind, object? value)
    {
        static string Hex(string type, byte[] bytes) => "hex" + type + ":" + BitConverter.ToString(bytes).Replace('-', ',');
        static byte[] Wide(string text) => Encoding.Unicode.GetBytes(text + '\0');
        return (kind, value) switch
        {
            (RegistryValueKind.String, string s) when s.IndexOfAny(['\r','\n']) < 0 => Quote(s),
            (RegistryValueKind.String, string s) => Hex("(1)", Wide(s)),
            (RegistryValueKind.ExpandString, string s) => Hex("(2)", Wide(s)),
            (RegistryValueKind.MultiString, string[] items) => Hex("(7)", Wide(string.Join('\0', items) + '\0')),
            (RegistryValueKind.Binary, byte[] bytes) => Hex("", bytes),
            (RegistryValueKind.None, byte[] bytes) => Hex("(0)", bytes),
            (RegistryValueKind.DWord, int n) => $"dword:{n:x8}",
            (RegistryValueKind.QWord, long n) => Hex("(b)", BitConverter.GetBytes(n)),
            _ => throw new InvalidDataException($"Unsupported or changed value ({kind}). Select a smaller branch and retry.")
        };
    }
}
