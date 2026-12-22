using System.Text.Json.Serialization;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Packaging;

/// <summary>
/// Base class of every part of a package (MSI, registry, shortcut, ...).
/// Each component has its own context, so one package can combine System and User parts.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(MsiComponent), "msi")]
[JsonDerivedType(typeof(MsixComponent), "msix")]
[JsonDerivedType(typeof(ExeComponent), "exe")]
[JsonDerivedType(typeof(WingetComponent), "winget")]
[JsonDerivedType(typeof(ChocolateyComponent), "chocolatey")]
[JsonDerivedType(typeof(PowerShellScriptComponent), "powershell")]
[JsonDerivedType(typeof(RegistryComponent), "registry")]
[JsonDerivedType(typeof(ShortcutComponent), "shortcut")]
[JsonDerivedType(typeof(FileFolderComponent), "filefolder")]
[JsonDerivedType(typeof(ScheduledTaskComponent), "scheduledtask")]
public abstract class PackageComponent
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [JsonIgnore]
    public abstract ComponentKind Kind { get; }

    public InstallContext Context { get; set; }

    /// <summary>Bitness of the Win32 app this component belongs to. Older package files default to 64-bit.</summary>
    public PackageArchitecture Architecture { get; set; } = PackageArchitecture.X64;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AppInstance { get; set; }

    /// <summary>The Win32 app this component belongs to.</summary>
    [JsonIgnore]
    public AppTarget Target
    {
        get => new(Context, Architecture, AppInstance);
        set { Context = value.Context; Architecture = value.Architecture; AppInstance = value.Instance; }
    }

    /// <summary>Optional friendly name shown in the package editor.</summary>
    public string DisplayName { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    [JsonIgnore]
    public ComponentDescriptor Descriptor => ComponentCatalog.Get(Kind);

    /// <summary>Name to show in lists: the custom display name, otherwise the component type.</summary>
    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? AutomaticTitle : DisplayName.Trim();

    [JsonIgnore]
    public string AutomaticTitle => this switch
    {
        MsiComponent msi when !string.IsNullOrWhiteSpace(msi.MsiPath) => Path.GetFileName(msi.MsiPath),
        ExeComponent exe when !string.IsNullOrWhiteSpace(exe.ExePath) => Path.GetFileName(exe.ExePath),
        MsixComponent msix when !string.IsNullOrWhiteSpace(msix.PackagePath) => Path.GetFileName(msix.PackagePath),
        WingetComponent w when !string.IsNullOrWhiteSpace(w.PackageId) => $"WinGet · {w.PackageId}",
        ChocolateyComponent ch when !string.IsNullOrWhiteSpace(ch.PackageId) => $"Chocolatey · {ch.PackageId}",
        PowerShellScriptComponent ps => ps.AutoName,
        ShortcutComponent { Shortcuts: [var link] } when !string.IsNullOrWhiteSpace(link.Name) => $"Shortcut · {link.Name}",
        FileFolderComponent files when files.Items.Count == 1 && !string.IsNullOrWhiteSpace(files.Items[0].DestinationPath)
            => $"{files.Items[0].Action} · {Path.GetFileName(files.Items[0].DestinationPath.TrimEnd('\\'))}",
        ScheduledTaskComponent task when !string.IsNullOrWhiteSpace(task.TaskName) => $"Task: {task.TaskName.Trim()}",
        _ => Descriptor.DisplayName
    };

    /// <summary>Checks whether the component is complete enough to generate scripts for.</summary>
    public IEnumerable<ValidationIssue> Validate()
    {
        if (!Descriptor.Supports(Context))
            yield return Error($"{Descriptor.DisplayName} is not supported in {Context.DisplayName()} context.");

        foreach (var issue in ValidateCore())
            yield return issue;
    }

    protected abstract IEnumerable<ValidationIssue> ValidateCore();

    protected ValidationIssue Error(string message) => new(ValidationSeverity.Error, message, Id);
    protected ValidationIssue Warning(string message) => new(ValidationSeverity.Warning, message, Id);

    protected IEnumerable<ValidationIssue> ValidatePackageId(string id, string? version, string label)
    {
        static bool Valid(string text) => System.Text.RegularExpressions.Regex.IsMatch(text, @"\A[A-Za-z0-9][A-Za-z0-9._+-]*\z");
        if (string.IsNullOrWhiteSpace(id) || !Valid(id)) yield return Error($"Enter a valid {label}.");
        if (!string.IsNullOrWhiteSpace(version) && !Valid(version)) yield return Error("Enter a valid package version.");
    }

    protected IEnumerable<ValidationIssue> Required(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield return Error($"{fieldName} is required.");
    }

    public override string ToString() => $"{Title} ({Context.DisplayName()}, {Architecture.DisplayName()})";
}

public enum ValidationSeverity
{
    Warning,
    Error
}

public sealed record ValidationIssue(ValidationSeverity Severity, string Message, Guid? ComponentId = null);
