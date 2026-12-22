using System.Text;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Wizard;

/// <summary>One checked cell in the wizard's component grid: a component type in one Win32 app.</summary>
public readonly record struct ComponentSelection(ComponentKind Kind, AppTarget Target);

/// <summary>
/// All choices made in the "New package" wizard. Kept free of UI code so the rules can be tested
/// and so other front-ends (command line, templates) can create packages the same way.
///
/// Simple mode: one Win32 app, one of the four variants (System/User × 32/64-bit; default System 32-bit).
/// Multi mode: several Win32 apps in a chosen order, including repeated variants.
/// </summary>
public sealed class PackageWizardState
{
    /// <summary>Characters Windows does not allow in folder names (fixed list, independent of the OS running the code).</summary>
    private static readonly char[] InvalidWindowsNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private readonly HashSet<ComponentSelection> _selections = [];
    private readonly Dictionary<AppTarget, string> _appNames = [];
    private readonly List<AppTarget> _multiTargets = [PackageProject.DefaultVariant];

    /// <summary>False = simple (one .intunewin), true = multi (several).</summary>
    public bool MultiMode { get; set; }

    /// <summary>The variant of a simple package.</summary>
    public AppTarget SimpleTarget { get; set; } = PackageProject.DefaultVariant;

    /// <summary>Each User app gets an Intune dependency on the System app of the same bitness (when it installs earlier).</summary>
    public bool UserAppDependsOnSystemApp { get; set; } = true;

    /// <summary>The Win32 apps the choices produce, in install order.</summary>
    public IReadOnlyList<AppTarget> Targets => MultiMode ? _multiTargets.ToList() : [SimpleTarget];

    public int AppCount => Targets.Count;

    /// <summary>Multi mode: the selected variants in install order.</summary>
    public IReadOnlyList<AppTarget> MultiTargets => _multiTargets;

    /// <summary>Multi mode: replaces the selected variants (order = install order, duplicates ignored).</summary>
    public void SetMultiTargets(IEnumerable<AppTarget> targets)
    {
        _multiTargets.Clear();
        foreach (var target in targets)
            if (!_multiTargets.Contains(target)) _multiTargets.Add(target);
    }

    /// <summary>Custom app name (null = default name).</summary>
    public string? GetAppName(AppTarget target) => _appNames.GetValueOrDefault(target);

    public void SetAppName(AppTarget target, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) _appNames.Remove(target);
        else _appNames[target] = name.Trim();
    }

    public string DefaultAppName(AppTarget target) => PackageProject.DefaultAppName(Name.Trim(), target, AppCount > 1);

    public string EffectiveAppName(AppTarget target) => GetAppName(target) ?? DefaultAppName(target);

    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Publisher { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? CustomerName { get; set; }

    public IReadOnlyCollection<ComponentSelection> Selections => _selections;

    public bool IsSelected(ComponentKind kind, AppTarget target) => _selections.Contains(new(kind, target));

    public bool CanSelect(ComponentKind kind, AppTarget target) =>
        Targets.Contains(target) && ComponentCatalog.Get(kind).Supports(target.Context);

    public void SetSelected(ComponentKind kind, AppTarget target, bool selected)
    {
        var selection = new ComponentSelection(kind, target);
        if (selected && CanSelect(kind, target))
            _selections.Add(selection);
        else
            _selections.Remove(selection);
    }

    /// <summary>Drops selections that no longer fit after the app choice changed.</summary>
    public void PruneSelections() => _selections.RemoveWhere(s => !CanSelect(s.Kind, s.Target));

    public IReadOnlyList<string> ValidateApps()
    {
        var errors = new List<string>();
        if (MultiMode && _multiTargets.Count == 0)
            errors.Add("Select at least one Win32 app.");
        return errors;
    }

    public IReadOnlyList<string> ValidateComponents()
    {
        PruneSelections();
        var errors = new List<string>();

        if (_selections.Count == 0)
            errors.Add("Select at least one component.");
        else if (AppCount > 1)
            foreach (var target in Targets.Where(t => _selections.All(s => s.Target != t)))
                errors.Add($"Select at least one component for the {target.DisplayName(true)}, or remove that app in step 1.");

        return errors;
    }

    public IReadOnlyList<string> ValidateDetails()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Name))
            errors.Add("Package name is required.");
        else if (Name.IndexOfAny(InvalidWindowsNameChars) >= 0 || Name.Any(char.IsControl))
            errors.Add("Package name contains characters that are not allowed in a folder name.");

        if (string.IsNullOrWhiteSpace(Version))
            errors.Add("Package version is required.");

        foreach (var target in Targets.Where(t => GetAppName(t) is not null))
        {
            if (EffectiveAppName(target).IndexOfAny(InvalidWindowsNameChars) >= 0 || EffectiveAppName(target).Any(char.IsControl))
                errors.Add($"The name of the {target.DisplayName(true)} contains characters that are not allowed in a folder name.");
        }

        if (Targets.GroupBy(EffectiveAppName, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            errors.Add("Each Win32 app needs its own name.");

        return errors;
    }

    public PackageProject BuildProject()
    {
        var errors = ValidateApps().Concat(ValidateComponents()).Concat(ValidateDetails()).ToList();
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors));

        var project = new PackageProject
        {
            Name = Name.Trim(),
            Version = Version.Trim(),
            Publisher = Publisher.Trim(),
            Description = Description.Trim(),
            CustomerName = string.IsNullOrWhiteSpace(CustomerName) ? null : CustomerName.Trim()
        };

        var targets = Targets;
        foreach (var target in targets)
        {
            var app = new PackageApp { Key = target.Key, Name = GetAppName(target) };
            var system = new AppTarget(InstallContext.System, target.Architecture);
            if (UserAppDependsOnSystemApp && target.Context == InstallContext.User
                && targets.TakeWhile(t => t != target).Contains(system))
                app.DependsOn.Add(system.Key);
            project.Apps.Add(app);
        }
        project.NormalizeApps();

        // Add in catalog install order so every app starts with a sensible order.
        foreach (var target in targets)
        foreach (var descriptor in ComponentCatalog.All.OrderBy(d => d.InstallOrder))
        {
            if (IsSelected(descriptor.Kind, target))
                project.AddComponent(descriptor.Kind, target);
        }

        // A new project is unsaved (IsDirty = true), so closing it asks to save first.
        return project;
    }

    public string BuildSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Package:    {Name.Trim()} {Version.Trim()}");
        if (!string.IsNullOrWhiteSpace(Publisher)) sb.AppendLine($"Publisher:  {Publisher.Trim()}");
        if (!string.IsNullOrWhiteSpace(CustomerName)) sb.AppendLine($"Customer:   {CustomerName.Trim()}");
        sb.AppendLine($"Mode:       {(MultiMode ? "Multi" : "Simple")}");
        sb.AppendLine($"Output:     {AppCount} Win32 app(s) / .intunewin file(s)");

        var targets = Targets;
        foreach (var target in targets)
        {
            sb.AppendLine();
            sb.AppendLine($"{target.DisplayName(true)}: {EffectiveAppName(target)}");
            sb.AppendLine($"  Install behavior: {target.Context.IntuneInstallBehavior()}");
            sb.AppendLine($"  Bitness:          {target.Architecture.DisplayName()} (requires {target.Architecture.IntuneRequirement()})");
            var system = new AppTarget(InstallContext.System, target.Architecture);
            if (target.Context == InstallContext.User && targets.TakeWhile(t => t != target).Contains(system))
                sb.AppendLine(UserAppDependsOnSystemApp
                    ? $"  Dependency:       {system.DisplayName(true)} (installed first)"
                    : "  Dependency:       none");

            var items = ComponentCatalog.All
                .OrderBy(d => d.InstallOrder)
                .Where(d => IsSelected(d.Kind, target))
                .ToList();

            if (items.Count == 0)
                sb.AppendLine("  (no components)");

            var step = 1;
            foreach (var d in items)
                sb.AppendLine($"  {step++}. {d.DisplayName,-18} {d.HintFor(target.Context)}");
        }

        if (!string.IsNullOrWhiteSpace(Description))
        {
            sb.AppendLine();
            sb.AppendLine("Description:");
            sb.AppendLine(Description.Trim());
        }

        return sb.ToString();
    }
}
