using System.Text.Json;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Packaging;

/// <summary>Copies a component within its app or to another app of the same package.</summary>
public static class ComponentCopy
{
    /// <summary>An independent copy with new IDs, adjusted to the target app. It is not part of the package yet.</summary>
    public static PackageComponent Create(PackageComponent original, AppTarget target)
    {
        if (!original.Descriptor.Supports(target.Context))
            throw new InvalidOperationException($"{original.Descriptor.DisplayName} cannot be used in {target.Context.DisplayName()} context.");
        var options = PackageProjectSerializer.Options;
        var copy = JsonSerializer.Deserialize<PackageComponent>(JsonSerializer.Serialize(original, options), options)!;
        var sameApp = original.Target == target;
        // Scripts and detection use these IDs for their markers and receipts: they must be unique.
        copy.Id = Guid.NewGuid();
        copy.Target = target;
        if (!sameApp) Fit(copy, original.Context, target);
        switch (copy)
        {
            case FileFolderComponent files:
                foreach (var item in files.Items) item.Id = Guid.NewGuid();
                break;
            case PowerShellScriptComponent script when target.Architecture == PackageArchitecture.X86:
                script.Force64BitPowerShell = sameApp && script.Force64BitPowerShell;
                break;
            case ScheduledTaskComponent task when sameApp && task.TaskName.Trim().Length > 0:
                // Two tasks with one name would overwrite each other on the device.
                task.TaskName = task.TaskName.Trim() + " copy";
                break;
        }
        return copy;
    }

    /// <summary>Settings that only fit the app or context where the component was before.</summary>
    internal static void Fit(PackageComponent component, InstallContext from, AppTarget to)
    {
        switch (component)
        {
            case ExeComponent exe:
                // Found by a test in the other app's registry view.
                exe.DetectionKey = exe.DetectionView = null;
                break;
            case MsixComponent { Metadata: { } metadata } msix when from != to.Context:
                msix.MinimumVersion = metadata.SuggestedMinimum(to.Context);
                break;
        }
    }

    /// <summary>Files in the source folder of the original app that a copy in another app needs as well.</summary>
    public static IReadOnlyList<string> RequiredSources(PackageComponent original, AppTarget target) =>
        original is FileFolderComponent files && original.Target != target
            ? files.Items.Where(i => i.Action == FileFolderAction.Copy && !string.IsNullOrWhiteSpace(i.SourcePath))
                .Select(i => i.SourcePath!).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

    /// <summary>Points the copy to the files as they are named in the other app's source folder.</summary>
    public static void MapSources(PackageComponent copy, IReadOnlyList<string> sources, IReadOnlyList<string> imported)
    {
        if (copy is not FileFolderComponent files) return;
        foreach (var item in files.Items)
            for (var i = 0; i < sources.Count; i++)
                if (string.Equals(item.SourcePath, sources[i], StringComparison.OrdinalIgnoreCase))
                {
                    item.SourcePath = imported[i];
                    break;
                }
    }
}
