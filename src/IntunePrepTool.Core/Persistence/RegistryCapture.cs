using System.Runtime.Versioning;
using System.Text;
using IntunePrepTool.Core.Packaging;
using RegistryEntry = IntunePrepTool.Core.Packaging.Components.RegistryEntry;
using Microsoft.Win32;

namespace IntunePrepTool.Core.Persistence;

public sealed record CapturedValue(string Key, string Name, string Data)
{
    internal string Id => Key + '\0' + Name;
}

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

    public static List<RegistryChange> Compare(IEnumerable<CapturedValue> before, IEnumerable<CapturedValue> after)
    {
        var old = before.ToDictionary(v => v.Id, StringComparer.OrdinalIgnoreCase);
        var changes = new List<RegistryChange>();
        foreach (var value in after)
        {
            old.Remove(value.Id, out var previous);
            if (previous?.Data != value.Data) changes.Add(new(previous, value));
        }
        foreach (var previous in old.Values) changes.Add(new(previous, null));
        return changes;
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Export(IEnumerable<CapturedValue> values)
    {
        var text = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
        foreach (var key in values.GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            text.Append("\r\n[").Append(key.Key).Append("]\r\n");
            foreach (var value in key)
            {
                if (value.Name.IndexOfAny(['\r','\n']) >= 0 || value.Key.IndexOfAny(['\r','\n']) >= 0)
                    throw new InvalidDataException("A key or value name contains a line break.");
                text.Append(value.Name == "" ? "@" : Quote(value.Name)).Append('=');
                var data = value.Data;
                if (data.StartsWith("hex", StringComparison.Ordinal))
                {
                    var offset = 0;
                    while (data.Length - offset > 78)
                    {
                        var end = data.LastIndexOf(',', offset + 76);
                        if (end <= offset) break;
                        text.Append(data, offset, end + 1 - offset).Append("\\\r\n  ");
                        offset = end + 1;
                    }
                    data = data[offset..];
                }
                text.Append(data).Append("\r\n");
            }
        }
        return text.ToString();
    }

    [SupportedOSPlatform("windows")]
    public static List<CapturedValue> Read(RegistryHive hive, RegistryView view, string path, CancellationToken token)
    {
        if (hive is not (RegistryHive.CurrentUser or RegistryHive.LocalMachine) ||
            !path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) ||
            path.Split('\\').Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            throw new ArgumentException(@"Select an application key such as Software\Contoso.");
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var start = root.OpenSubKey(path, writable: false);
        var values = new List<CapturedValue>();
        int keys = 0;
        if (start != null) Visit(start);
        return values;

        void Visit(RegistryKey key)
        {
            token.ThrowIfCancellationRequested();
            if (++keys > 10000) throw new InvalidDataException("More than 10,000 keys. Select a smaller branch.");
            foreach (var name in key.GetValueNames())
            {
                token.ThrowIfCancellationRequested();
                if (values.Count >= 25000) throw new InvalidDataException("More than 25,000 values. Select a smaller branch.");
                var data = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                values.Add(new(key.Name, name, Encode(key.GetValueKind(name), data)));
            }
            foreach (var name in key.GetSubKeyNames())
            {
                using var child = key.OpenSubKey(name, false) ?? throw new IOException("Registry changed while reading. Try again.");
                Visit(child);
            }
        }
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
