using System.Text;
using IntunePrepTool.Core.Configuration;

namespace IntunePrepTool.Core.Customers;

/// <summary>A customer as stored by IntunePrepTool 1.x in config_customerinfo.csv.</summary>
public sealed record LegacyCustomer(string Name, string PackageFolder, string TargetLogFolder, string DownloadFolder, string BuildingBlocksFolder)
{
    /// <summary>
    /// The 2.0 customer. 1.x had separate folders; 2.0 uses one root with fixed subfolders,
    /// so the 1.x package folder becomes the root (existing files are not moved).
    /// </summary>
    public Customer ToCustomer() => new()
    {
        Name = Name,
        RootFolder = PackageFolder,
        // 1.x had one log folder (used by system scripts); the User app gets the 2.0 default.
        SystemLogFolder = Customer.IsDeviceFolder(TargetLogFolder) ? TargetLogFolder : Customer.DefaultSystemLogFolder,
        UserLogFolder = Customer.DefaultUserLogFolder
    };
}

/// <summary>Reads the 1.x customer file (Export-Csv format).</summary>
public static class LegacyCustomerImport
{
    public static string DefaultPath => AppPaths.LegacyCustomersCsv;

    public static bool Available(string? path = null) => File.Exists(path ?? DefaultPath);

    public static IReadOnlyList<LegacyCustomer> Read(string? path = null) => Parse(File.ReadAllText(path ?? DefaultPath));

    public static IReadOnlyList<LegacyCustomer> Parse(string csv)
    {
        var rows = ReadRows(csv).Where(r => r.Count > 0 && !(r.Count == 1 && r[0].Length == 0)).ToList();
        if (rows.Count == 0) return [];

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        string Get(List<string> row, string column)
        {
            var index = header.IndexOf(column);
            return index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;
        }

        return rows.Skip(1)
            .Select(r => new LegacyCustomer(Get(r, "customername"), Get(r, "packagefolder"), Get(r, "logfoldertarget"),
                Get(r, "downloadpath"), Get(r, "buildingblockspath")))
            .Where(c => c.Name.Length > 0 && !c.Name.StartsWith("Enter ", StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>Minimal RFC 4180 reader: quoted fields, doubled quotes, commas and line breaks inside quotes.</summary>
    private static IEnumerable<List<string>> ReadRows(string text)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                yield return row;
                row = [];
            }
            else field.Append(c);
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }
}
