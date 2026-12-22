using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views.Editors;

internal abstract class SourceEditorBase : EditorBase
{
    internal event Action? SavePackage;
    protected void SaveSource() => SavePackage?.Invoke();
    private readonly ModernButton _open = new("Open source directory");
    protected void RefreshSourceButtons(PackageProject project, PackageComponent component) =>
        PathProbe.Folder(this, project.SourceFolderFor(component.Target), exists => _open.Enabled = exists);

    protected void AddSourceButtons(PackageComponent component, PackageProject project, Action? refresh = null)
    {
        var directories = Ui.Row(S(6));
        var prepare = new ModernButton("Create package directory");
        var open = _open;
        RefreshSourceButtons(project, component);
        directories.Controls.AddRange([prepare, open]);
        AddSection(directories);
        AddSection(Ui.Caption("Supporting files in this directory are included in every build of this app.", S(520)));
        prepare.Click += async (_, _) =>
        {
            if (project.FilePath == null) SavePackage?.Invoke();
            if (project.FilePath == null) return;
            try
            {
                if (await PrepareSourcesAsync(project, component) == null) return;
                refresh?.Invoke();
                open.Enabled = true;
                SavePackage?.Invoke();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Package directory", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        open.Click += (_, _) =>
        {
            try
            {
                var folder = project.SourceFolderFor(component.Target);
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("Create the source directory first.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Source directory", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
    }
}
