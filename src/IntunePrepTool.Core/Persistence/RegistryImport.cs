using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Persistence;

// Parse Registry Editor exports as data. Never invoke reg.exe or touch the local registry.
public static class RegistryImport
{
    public static List<RegistryEntry> Read(string file, InstallContext context, bool uninstall)
    {
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), true);
        return Parse(reader.ReadToEnd(), context, uninstall);
    }

    public static List<RegistryEntry> Parse(string text, InstallContext context, bool uninstall)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines[0].TrimStart('\uFEFF').Trim() != "Windows Registry Editor Version 5.00")
            throw new InvalidDataException("Choose a Windows Registry Editor Version 5.00 export.");
        var hive = context == InstallContext.User ? @"HKEY_CURRENT_USER\" : @"HKEY_LOCAL_MACHINE\";
        var component = new RegistryComponent { Context = context };
        string? key = null;
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            try
            {
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    bool remove = line.StartsWith("[-", StringComparison.Ordinal);
                    var path = line[(remove ? 2 : 1)..^1];
                    if (!path.StartsWith(hive, StringComparison.OrdinalIgnoreCase))
                        throw new FormatException($"This action accepts only {hive} keys.");
                    key = path[hive.Length..];
                    if (remove)
                    {
                        component.Entries.Add(new() { KeyPath = key, Action = RegistryAction.RemoveKey, OnUninstall = uninstall });
                        key = null;
                    }
                    continue;
                }
                if (key == null) throw new FormatException("Expected a registry key.");
                var offset = 0;
                var name = line[0] == '@' ? "" : Quoted(line, ref offset);
                if (line[0] == '@') offset++;
                var tail = line[offset..].TrimStart();
                if (!tail.StartsWith('=')) throw new FormatException("Expected '=' after the value name.");
                var value = tail[1..].Trim();
                if (value.StartsWith("hex", StringComparison.OrdinalIgnoreCase) && value.EndsWith('\\'))
                {
                    var joined = new StringBuilder();
                    while (value.EndsWith('\\'))
                    {
                        joined.Append(value[..^1]);
                        if (++i >= lines.Length) throw new FormatException("Incomplete multiline data.");
                        value = lines[i].Trim();
                    }
                    value = joined.Append(value).ToString();
                }
                var entry = new RegistryEntry { KeyPath = key, ValueName = name, OnUninstall = uninstall };
                Decode(entry, value);
                component.Entries.Add(entry);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or DecoderFallbackException)
            {
                throw new InvalidDataException($"Line {i + 1}. {ex.Message}", ex);
            }
        }
        if (component.Validate().FirstOrDefault() is { } problem) throw new InvalidDataException(problem.Message);
        return component.Entries;
    }

    private static string Quoted(string text, ref int pos)
    {
        if (text[pos++] != '"') throw new FormatException("Expected quoted text.");
        var result = new StringBuilder();
        while (pos < text.Length)
        {
            var ch = text[pos++];
            if (ch == '"') return result.ToString();
            if (ch == '\\')
            {
                if (pos == text.Length || text[pos] is not ('\\' or '"')) throw new FormatException("Invalid escape.");
                ch = text[pos++];
            }
            result.Append(ch);
        }
        throw new FormatException("Missing closing quote.");
    }

    private static void Decode(RegistryEntry entry, string value)
    {
        if (value == "-") { entry.Action = RegistryAction.RemoveValue; return; }
        if (value.StartsWith('"'))
        {
            int offset = 0;
            entry.Value = Quoted(value, ref offset);
            if (offset != value.Length) throw new FormatException("Unexpected text after the string.");
            return;
        }
        var parts = value.Split(':', 2);
        if (parts.Length != 2) throw new FormatException("Unsupported registry data.");
        var type = parts[0].ToLowerInvariant();
        if (type == "dword")
        {
            entry.ValueKind = RegistryValueKind.DWord;
            entry.Value = uint.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            return;
        }
        var bytes = parts[1].Length == 0 ? Array.Empty<byte>() : parts[1].Split(',').Select(s => Convert.FromHexString(s.Trim()) is [var b]
            ? b : throw new FormatException("Expected a byte.")).ToArray();
        switch (type)
        {
            case "hex":
                entry.ValueKind = RegistryValueKind.Binary;
                entry.Value = Convert.ToHexString(bytes);
                break;
            case "hex(b)" when bytes.Length == 8:
                entry.ValueKind = RegistryValueKind.QWord;
                entry.Value = BinaryPrimitives.ReadUInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture);
                break;
            case "hex(1)":
            case "hex(2)":
            case "hex(7)":
                var multi = type == "hex(7)";
                entry.ValueKind = multi ? RegistryValueKind.MultiString :
                    type == "hex(1)" ? RegistryValueKind.String : RegistryValueKind.ExpandString;
                var decoded = new UnicodeEncoding(false, false, true).GetString(bytes).TrimEnd('\0');
                if (multi && decoded.IndexOfAny(['\r', '\n']) >= 0) throw new FormatException("Unsupported line break in multi-string.");
                entry.Value = multi ? decoded.Replace("\0", Environment.NewLine) : decoded;
                break;
            default: throw new FormatException($"Unsupported registry data type or size: {type}.");
        }
    }
}
