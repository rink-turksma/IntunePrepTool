using System.Diagnostics;
using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.App.UI;

internal static class OrcaLauncher
{
    internal static ProcessStartInfo StartInfo(string file)
    {
        if (!string.Equals(Path.GetExtension(file), ".msi", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
            throw new FileNotFoundException($"MSI file not found: {file}");
        return new ProcessStartInfo(OrcaPrerequisite.OrcaPath)
        {
            UseShellExecute = false,
            ArgumentList = { Path.GetFullPath(file) }
        };
    }

    public static void Open(IWin32Window owner, string? file = null)
    {
        try
        {
            if (!File.Exists(OrcaPrerequisite.OrcaPath))
                throw new FileNotFoundException("Orca was not found. Open Prerequisites to install it.");
            if (file is null)
            {
                using var dialog = new OpenFileDialog { Filter = "Windows Installer (*.msi)|*.msi", Title = "Open MSI in Orca" };
                if (dialog.ShowDialog(owner) != DialogResult.OK) return;
                file = dialog.FileName;
            }
            using var process = Process.Start(StartInfo(file));
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "Open in Orca", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
