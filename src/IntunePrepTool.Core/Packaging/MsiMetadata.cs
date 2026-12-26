using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace IntunePrepTool.Core.Packaging;

/// <summary>Reads the Property table with Windows Installer, without starting the installation or custom actions.</summary>
public sealed record MsiMetadata(string Name, string Version, string Code, string Manufacturer)
{
    public static MsiMetadata Read(string path)
    {
        Check(MsiOpenDatabaseW(path, IntPtr.Zero, out var database));
        try
        {
            string Property(string key)
            {
                Check(MsiDatabaseOpenViewW(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{key}'", out var view));
                try
                {
                    Check(MsiViewExecute(view, 0));
                    var result = MsiViewFetch(view, out var record);
                    if (result == 259) return ""; // ERROR_NO_MORE_ITEMS
                    Check(result);
                    try
                    {
                        var buffer = new StringBuilder(1024);
                        int length = buffer.Capacity;
                        Check(MsiRecordGetStringW(record, 1, buffer, ref length));
                        return buffer.ToString();
                    }
                    finally { MsiCloseHandle(record); }
                }
                finally { MsiCloseHandle(view); }
            }

            return new(Property("ProductName"), Property("ProductVersion"), Property("ProductCode"), Property("Manufacturer"));
        }
        finally { MsiCloseHandle(database); }
    }

    private static void Check(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiOpenDatabaseW(string path, IntPtr mode, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiDatabaseOpenViewW(uint database, string sql, out uint view);
    [DllImport("msi.dll")]
    private static extern int MsiViewExecute(uint view, uint record);
    [DllImport("msi.dll")]
    private static extern int MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiRecordGetStringW(uint record, int field, StringBuilder value, ref int length);
    [DllImport("msi.dll")]
    private static extern int MsiCloseHandle(uint handle);
}
