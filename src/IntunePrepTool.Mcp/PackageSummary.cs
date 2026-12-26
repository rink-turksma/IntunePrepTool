using System.Text.Json;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Mcp;

internal static class PackageSummary
{
    // Never return the model, action titles, source paths or free-form validation messages.
    public static JsonElement Create(PackageProject project, string? savedVersion, int maxIssues = 16)
    {
        const int maxApps = 12, maxActions = 16;
        const int maxLabel = 96;
        var apps = project.GetWin32Apps();
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(project.Name)) issues.Add("name");
        if (string.IsNullOrWhiteSpace(savedVersion)) issues.Add("version");
        if (string.IsNullOrWhiteSpace(project.CustomerName)) issues.Add("customer");
        if (apps.Count == 0) issues.Add("apps");
        if (apps.Select(a => a.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != apps.Count)
            issues.Add("duplicateAppName");
        if (project.Components.Any(c => !apps.Any(a => a.Target == c.Target))) issues.Add("unassignedAction");

        foreach (var app in apps)
        {
            if (app.Components.Count == 0) issues.Add($"{app.Key}.actions");
            for (int i = 0; i < app.Components.Count; i++)
            {
                var action = app.Components[i];
                if (!action.Validate().Any(v => v.Severity == ValidationSeverity.Error)) continue;
                var prefix = $"{app.Key}.{i + 1}.{action.Kind}";
                foreach (var field in IssueFields(action)) issues.Add($"{prefix}.{field}");
            }
        }

        bool clipped = false;
        string? Label(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var label = value.Trim();
            if (label.Length > maxLabel)
            {
                clipped = true;
                var end = char.IsHighSurrogate(label[maxLabel - 1]) ? maxLabel - 1 : maxLabel;
                label = label[..end] + "…";
            }
            return new string(label.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }

        return JsonSerializer.SerializeToElement(new
        {
            schema = 1,
            name = Label(project.Name),
            version = Label(savedVersion),
            customer = Label(project.CustomerName),
            apps = apps.Take(maxApps).Select(a => new
            {
                key = a.Key,
                actions = a.Components.Take(maxActions).Select(c => c.Kind.ToString())
            }),
            issues = issues.Take(maxIssues),
            truncated = clipped || apps.Count > maxApps || apps.Any(a => a.Components.Count > maxActions) || issues.Count > maxIssues
        });
    }

    internal static IEnumerable<string> IssueFields(PackageComponent action)
    {
        switch (action)
        {
            case MsiComponent msi:
                var missingPath = string.IsNullOrWhiteSpace(msi.MsiPath);
                var missingCode = !Guid.TryParse(msi.ProductCode, out var code) || code == Guid.Empty;
                if (missingPath) yield return "msiPath";
                if (missingCode) yield return "productCode";
                if (missingPath || missingCode) yield break;
                break;
            case ExeComponent exe:
                var missingExe = string.IsNullOrWhiteSpace(exe.ExePath);
                var missingMethod = exe.UninstallMode == ExeUninstallMode.Unconfigured;
                if (missingExe) yield return "exePath";
                if (missingMethod) yield return "uninstallMode";
                if (missingExe || missingMethod) yield break;
                break;
            case PowerShellScriptComponent ps when !ps.HasAction(false) && !ps.HasAction(true):
                yield return "installOrUninstall";
                yield break;
        }
        yield return "settings";
    }
}
