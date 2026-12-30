using System.Text.Json.Serialization;

namespace IntunePrepTool.Core.Packaging;

/// <summary>Intune "Device restart behavior" (win32LobApp.installExperience.deviceRestartBehavior).</summary>
public enum RestartBehavior
{
    /// <summary>Determine behavior based on return codes (Intune default).</summary>
    BasedOnReturnCode,

    /// <summary>App install may force a device restart.</summary>
    Allow,

    /// <summary>No specific action.</summary>
    Suppress,

    /// <summary>Intune will force a mandatory device restart.</summary>
    Force
}

public static class RestartBehaviorExtensions
{
    public static string DisplayName(this RestartBehavior behavior) => behavior switch
    {
        RestartBehavior.Allow => "App install may force a device restart",
        RestartBehavior.Suppress => "No specific action",
        RestartBehavior.Force => "Intune will force a mandatory device restart",
        _ => "Determine behavior based on return codes"
    };

    /// <summary>Value of deviceRestartBehavior in Microsoft Graph.</summary>
    public static string GraphValue(this RestartBehavior behavior) => behavior switch
    {
        RestartBehavior.Allow => "allow",
        RestartBehavior.Suppress => "suppress",
        RestartBehavior.Force => "force",
        _ => "basedOnReturnCode"
    };
}

/// <summary>
/// Settings of one Win32 app in a package. The order of <see cref="PackageProject.Apps"/> is the
/// install order; an app can only depend on apps above it, so dependencies never form a cycle.
/// Stored in the package file because the Intune upload needs the names and dependencies.
/// </summary>
public sealed class PackageApp
{
    /// <summary><see cref="AppTarget.Key"/>, e.g. "System-x64".</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>App name in Intune. Empty = the default name for this target.</summary>
    public string? Name { get; set; }

    /// <summary>Null inherits the older package description. An explicit empty value uses the app name.</summary>
    public string? CompanyPortalDescription { get; set; }

    /// <summary>Keys of the apps Intune must install first (Intune dependencies, "auto install").</summary>
    public List<string> DependsOn { get; set; } = [];

    /// <summary>Editable source folder of this app (absolute path), created by "Create package directory".</summary>
    public string? SourceFolder { get; set; }

    /// <summary>Detection also accepts a newer registered package version. False: exactly this version.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DetectNewerVersion { get; set; }

    /// <summary>Intune "Device restart behavior" of this Win32 app.</summary>
    public RestartBehavior RestartBehavior { get; set; } = RestartBehavior.BasedOnReturnCode;

    /// <summary>The most recent .intunewin built for this app (absolute path), used by the upload.</summary>
    public string? LastIntuneWin { get; set; }

    /// <summary>When <see cref="LastIntuneWin"/> was built.</summary>
    public DateTime? LastBuildUtc { get; set; }
    public string? LastBuildFingerprint { get; set; }

    /// <summary>Intune app ID per tenant name from earlier uploads (for dependencies and as supersedence suggestion).</summary>
    public Dictionary<string, string> IntuneAppIds
    {
        get => _intuneAppIds;
        // Loaded dictionaries get the case-insensitive comparer back (tenant names).
        set => _intuneAppIds = new(value ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, string> _intuneAppIds = new(StringComparer.OrdinalIgnoreCase);

    public DateTime? LastUploadUtc { get; set; }

    /// <summary>Tenant of <see cref="LastUploadUtc"/> (null in packages from before preview 41).</summary>
    public string? LastUploadTenant { get; set; }

    /// <summary>True when the last .intunewin is in this tenant already.</summary>
    public bool IsUploaded(string tenant) => LastUploadUtc > LastBuildUtc && IntuneAppIds.ContainsKey(tenant) &&
        string.Equals(LastUploadTenant ?? (IntuneAppIds.Count == 1 ? tenant : null), tenant, StringComparison.OrdinalIgnoreCase);

    /// <summary>Intune assignments per tenant name, used at every upload to that tenant.</summary>
    public Dictionary<string, List<AppAssignment>> Assignments
    {
        get => _assignments;
        set => _assignments = new(value ?? [], StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, List<AppAssignment>> _assignments = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public AppTarget Target => AppTarget.TryParse(Key, out var target) ? target : default;
}

/// <summary>
/// A package in progress: general info plus the ordered list of components.
/// Saved as a .iptpkg (JSON) file so a package can be reopened and rebuilt later.
/// </summary>
public sealed class PackageProject
{
    /// <summary>
    /// 3 = <see cref="Apps"/> is the only source of the Win32 apps (any mix of System/User × 32/64-bit).
    /// Version 1 and 2 files are migrated when loaded. Version 4 adds numbered app instances.
    /// </summary>
    public const int CurrentSchemaVersion = 4;

    /// <summary>The four Win32 app variants; a package uses one (simple) or several (multi).</summary>
    public static readonly IReadOnlyList<AppTarget> AllVariants =
    [
        new(InstallContext.System, PackageArchitecture.X86),
        new(InstallContext.System, PackageArchitecture.X64),
        new(InstallContext.User, PackageArchitecture.X86),
        new(InstallContext.User, PackageArchitecture.X64),
    ];

    /// <summary>Default variant for new packages: System, 32-bit.</summary>
    public static readonly AppTarget DefaultVariant = new(InstallContext.System, PackageArchitecture.X86);
    public const string FileExtension = ".iptpkg";

    // Older readers would silently merge actions with the first app. Block them only for numbered apps.
    private int _schemaVersion = 3;
    public int SchemaVersion
    {
        get => Math.Max(_schemaVersion, Apps.Any(a => a.Target.Instance > 0) ? CurrentSchemaVersion : 3);
        set => _schemaVersion = value;
    }

    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Publisher { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? CustomerName { get; set; }

    /// <summary>The library entry this working copy came from. Only a suggestion for where the next version belongs.</summary>
    public Guid? LibraryPackageId { get; set; }

    public byte[]? CompanyPortalLogoPng { get; set; }

    /// <summary>
    /// Schema 1/2 layout (System/User/both × 64/32/both). Only used to create <see cref="Apps"/> when that is
    /// empty (older files, or code that sets these before adding components); cleared afterwards.
    /// Schema 1 files without these values become a System, 64-bit package.
    /// </summary>
    public PackageContextMode? ContextMode { get; set; }

    /// <inheritdoc cref="ContextMode"/>
    public ArchitectureMode? ArchitectureMode { get; set; }

    /// <summary>The Win32 apps in install order, with name, dependencies and source folder. See <see cref="NormalizeApps"/>.</summary>
    public List<PackageApp> Apps { get; set; } = [];

    public List<PackageComponent> Components { get; set; } = [];

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    // ---- Schema 1 fields: read for migration only, never written again (null is not serialized) ----

    /// <summary>Schema 1: name of the User app. Migrated into <see cref="Apps"/>.</summary>
    public string? UserAppName { get; set; }

    /// <summary>Schema 1: User app depends on the System app. Migrated into <see cref="Apps"/>.</summary>
    public bool? UserAppDependsOnSystemApp { get; set; }

    /// <summary>Schema 1: editable System source folder. Migrated into <see cref="Apps"/>.</summary>
    public string? SystemSourceFolder { get; set; }

    /// <summary>Schema 1: editable User source folder. Migrated into <see cref="Apps"/>.</summary>
    public string? UserSourceFolder { get; set; }

    // ---------------------------------------------------------------------------------------------

    /// <summary>Where the project was last saved or opened from (not serialized).</summary>
    [JsonIgnore]
    public string? FilePath { get; set; }

    /// <summary>True when there are unsaved changes (not serialized).</summary>
    [JsonIgnore]
    public bool IsDirty { get; private set; }

    /// <summary>Raised after any change made through this class or <see cref="MarkDirty"/>.</summary>
    public event EventHandler? Changed;

    [JsonIgnore]
    public string FullName => string.IsNullOrWhiteSpace(Version) ? Name : $"{Name} {Version}";

    /// <summary>The Win32 apps of this package in install order.</summary>
    [JsonIgnore]
    public IReadOnlyList<AppTarget> Targets
    {
        get
        {
            NormalizeApps();
            return Apps.Select(a => a.Target).ToList();
        }
    }

    /// <summary>Multi mode: more than one Win32 app (.intunewin).</summary>
    [JsonIgnore]
    public bool HasMultipleApps => Targets.Count > 1;

    /// <summary>App labels always name the bitness ("System app (32-bit)").</summary>
    [JsonIgnore]
    public bool ShowArchitecture => true;

    /// <summary>"System, 32-bit" for a simple package, "3 Win32 apps" for a multi package.</summary>
    [JsonIgnore]
    public string LayoutDescription => Targets.Count == 1
        ? $"{Targets[0].Context.DisplayName()}, {Targets[0].Architecture.DisplayName()}"
        : $"Multi: {Targets.Count} Win32 apps";

    /// <summary>
    /// Default app name: the package name for a simple package; with several apps the context and bitness
    /// are added, e.g. "Contoso (System 32-bit)".
    /// </summary>
    public static string DefaultAppName(string name, AppTarget target, bool multipleApps) =>
        multipleApps ? $"{name} ({target.Context.DisplayName()} {target.Architecture.DisplayName()}){target.Suffix}" : name;

    public string DefaultAppName(AppTarget target) => DefaultAppName(Name.Trim(), target, HasMultipleApps);

    public PackageApp? FindApp(AppTarget target) =>
        Apps.FirstOrDefault(a => string.Equals(a.Key, target.Key, StringComparison.OrdinalIgnoreCase));

    private PackageApp App(AppTarget target)
    {
        NormalizeApps();
        return FindApp(target) ?? throw new InvalidOperationException($"This package does not have a {target.DisplayName(true)}.");
    }

    public string AppName(AppTarget target) =>
        FindApp(target)?.Name is { Length: > 0 } custom && !string.IsNullOrWhiteSpace(custom) ? custom.Trim() : DefaultAppName(target);

    public void SetAppName(AppTarget target, string? name)
    {
        App(target).Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        MarkDirty();
    }

    public string? SourceFolderFor(AppTarget target) => FindApp(target)?.SourceFolder;

    public void SetSourceFolder(AppTarget target, string? folder) => App(target).SourceFolder = folder;

    /// <summary>Apps the given app depends on (installed first by Intune).</summary>
    public IReadOnlyList<AppTarget> DependenciesOf(AppTarget target) =>
        FindApp(target)?.DependsOn.Select(k => AppTarget.TryParse(k, out var t) ? t : (AppTarget?)null)
            .Where(t => t is not null).Select(t => t!.Value).ToList() ?? [];

    /// <summary>Sets or clears a dependency. Only apps earlier in the install order are allowed.</summary>
    public void SetDependency(AppTarget app, AppTarget dependsOn, bool enabled)
    {
        NormalizeApps();
        var entry = App(app);
        if (enabled)
        {
            if (!CanDependOn(app, dependsOn))
                throw new InvalidOperationException($"{AppName(app)} can only depend on apps that install before it.");
            if (!entry.DependsOn.Contains(dependsOn.Key, StringComparer.OrdinalIgnoreCase)) entry.DependsOn.Add(dependsOn.Key);
        }
        else
        {
            entry.DependsOn.RemoveAll(k => string.Equals(k, dependsOn.Key, StringComparison.OrdinalIgnoreCase));
        }
        MarkDirty();
    }

    /// <summary>True when <paramref name="dependsOn"/> comes before <paramref name="app"/> in the install order.</summary>
    public bool CanDependOn(AppTarget app, AppTarget dependsOn)
    {
        var a = Apps.FindIndex(x => x.Target == app);
        var d = Apps.FindIndex(x => x.Target == dependsOn);
        return a >= 0 && d >= 0 && d < a;
    }

    /// <summary>
    /// Moves an app up (-1) or down (+1) in the install order. Dependencies that would point to a
    /// later app are removed, so the order and the dependencies always agree.
    /// </summary>
    public bool MoveApp(AppTarget target, int direction)
    {
        NormalizeApps();
        var index = Apps.FindIndex(a => a.Target == target);
        var other = index + Math.Sign(direction);
        if (index < 0 || other < 0 || other >= Apps.Count) return false;
        (Apps[index], Apps[other]) = (Apps[other], Apps[index]);
        RemoveBackwardDependencies();
        MarkDirty();
        return true;
    }

    private void RemoveBackwardDependencies()
    {
        for (var i = 0; i < Apps.Count; i++)
        {
            var earlier = Apps.Take(i).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Apps[i].DependsOn.RemoveAll(k => !earlier.Contains(k));
        }
    }

    /// <summary>
    /// Keeps <see cref="Apps"/> consistent: creates the apps from the schema 1/2 layout when the list is empty
    /// (default dependency User → System of the same bitness), drops unknown or duplicate keys and
    /// dependencies that do not point to an earlier app, and migrates schema 1 fields. Safe to call repeatedly.
    /// </summary>
    public void NormalizeApps()
    {
        if (Apps.Count == 0)
        {
            var contextMode = ContextMode ?? PackageContextMode.System;
            var architectures = (ArchitectureMode ?? Packaging.ArchitectureMode.X64).Architectures().ToList();
            foreach (var context in contextMode.Contexts())
            foreach (var architecture in architectures)
            {
                var app = new PackageApp { Key = new AppTarget(context, architecture).Key };
                if (context == InstallContext.User && contextMode == PackageContextMode.SystemAndUser && (UserAppDependsOnSystemApp ?? true))
                    app.DependsOn.Add(new AppTarget(InstallContext.System, architecture).Key);
                Apps.Add(app);
            }

            if (FindApp(new AppTarget(InstallContext.User, PackageArchitecture.X64)) is { } user && !string.IsNullOrWhiteSpace(UserAppName))
                user.Name = UserAppName.Trim();
            if (FindApp(new AppTarget(InstallContext.System, PackageArchitecture.X64)) is { } system && SystemSourceFolder is not null)
                system.SourceFolder = SystemSourceFolder;
            if (FindApp(new AppTarget(InstallContext.User, PackageArchitecture.X64)) is { } userApp && UserSourceFolder is not null)
                userApp.SourceFolder = UserSourceFolder;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Apps.RemoveAll(a => !AppTarget.TryParse(a.Key, out _) || !seen.Add(a.Target.Key));
        foreach (var app in Apps) app.Key = app.Target.Key; // canonical spelling

        ContextMode = null;
        ArchitectureMode = null;
        UserAppName = null;
        UserAppDependsOnSystemApp = null;
        SystemSourceFolder = UserSourceFolder = null;
        SchemaVersion = 3;

        RemoveBackwardDependencies();
    }

    /// <summary>
    /// Adds a Win32 app at the end of the install order. A User app depends on the System app of the
    /// same bitness by default, when the package has one.
    /// </summary>
    public PackageApp AddApp(AppTarget target)
    {
        NormalizeApps();
        if (FindApp(target) is not null) target = target.NextAvailable(Targets);
        var app = new PackageApp { Key = target.Key };
        var system = new AppTarget(InstallContext.System, target.Architecture);
        if (target.Context == InstallContext.User && FindApp(system) is not null) app.DependsOn.Add(system.Key);
        Apps.Add(app);
        MarkDirty();
        return app;
    }

    /// <summary>Removes a Win32 app with all its components. A package keeps at least one app.</summary>
    public void RemoveApp(AppTarget target)
    {
        NormalizeApps();
        if (Apps.Count <= 1) throw new InvalidOperationException("A package needs at least one Win32 app.");
        var app = FindApp(target) ?? throw new InvalidOperationException($"This package does not have a {target.DisplayName(true)}.");
        Apps.Remove(app);
        Components.RemoveAll(c => c.Target == target);
        foreach (var other in Apps) other.DependsOn.RemoveAll(k => string.Equals(k, target.Key, StringComparison.OrdinalIgnoreCase));
        MarkDirty();
    }

    /// <summary>
    /// Changes an app to another variant (e.g. System 32-bit → System 64-bit). Its components move along;
    /// fails when a component is not supported in the new context.
    /// </summary>
    public void ChangeAppTarget(AppTarget from, AppTarget to)
    {
        NormalizeApps();
        if (from == to) return;
        var app = FindApp(from) ?? throw new InvalidOperationException($"This package does not have a {from.DisplayName(true)}.");
        if (FindApp(to) is not null) throw new InvalidOperationException($"The package already has a {to.DisplayName(true)}.");
        var unsupported = Components.Where(c => c.Target == from && !c.Descriptor.Supports(to.Context)).ToList();
        if (unsupported.Count > 0)
            throw new InvalidOperationException($"{string.Join(", ", unsupported.Select(c => c.Title))} cannot be used in {to.Context.DisplayName()} context.");

        foreach (var component in Components.Where(c => c.Target == from))
        {
            component.Target = to;
            ComponentCopy.Fit(component, from.Context, to);
            if (component is Components.PowerShellScriptComponent script && to.Architecture == PackageArchitecture.X86 && from.Architecture != to.Architecture)
                script.Force64BitPowerShell = false;
        }
        foreach (var other in Apps)
            for (var i = 0; i < other.DependsOn.Count; i++)
                if (string.Equals(other.DependsOn[i], from.Key, StringComparison.OrdinalIgnoreCase)) other.DependsOn[i] = to.Key;
        app.Key = to.Key;
        // The source folder stays, whatever its name is: it can hold files that no component mentions.
        app.LastIntuneWin = null; // the last build is of the old variant
        app.LastBuildUtc = null;
        app.LastBuildFingerprint = null;
        RemoveBackwardDependencies();
        MarkDirty();
    }

    /// <summary>The Win32 apps (one .intunewin each) this package produces, in install order.</summary>
    public IReadOnlyList<Win32AppDefinition> GetWin32Apps()
    {
        NormalizeApps();
        return Apps.Select(app => new Win32AppDefinition(
                app.Target,
                AppName(app.Target),
                Version,
                SourceFolderName(app.Target),
                GetComponents(app.Target).ToList(),
                DependenciesOf(app.Target))
            {
                RestartBehavior = app.RestartBehavior,
                DetectNewerVersion = app.DetectNewerVersion,
                CompanyPortalDescription = app.CompanyPortalDescription ?? Description
            })
            .ToList();
    }

    /// <summary>Folder name of an app in build snapshots and source trees, e.g. "System x86".</summary>
    public string SourceFolderName(AppTarget target) => $"{target.Context.DisplayName()} {target.Architecture.ShortName()}{target.Suffix}";

    public IEnumerable<PackageComponent> GetComponents(AppTarget target) =>
        Components.Where(c => c.Target == target);

    public bool CanAdd(ComponentKind kind, AppTarget target) =>
        Targets.Contains(target) && ComponentCatalog.Get(kind).Supports(target.Context);

    /// <summary>Adds a component to the first app of this context (convenience when the package has one app per context).</summary>
    public PackageComponent AddComponent(ComponentKind kind, InstallContext context) =>
        AddComponent(kind, Targets.FirstOrDefault(t => t.Context == context, new AppTarget(context, PackageArchitecture.X64)));

    /// <summary>Adds a component and places it according to the default install order.</summary>
    public PackageComponent AddComponent(ComponentKind kind, AppTarget target)
    {
        if (!Targets.Contains(target))
            throw new InvalidOperationException($"This package does not have a {target.DisplayName(true)}.");

        var component = ComponentCatalog.Create(kind, target.Context);
        component.Target = target;
        // A PowerShell action follows the bitness of its app unless the user forces 64-bit.
        if (component is Components.PowerShellScriptComponent script && target.Architecture == PackageArchitecture.X86)
            script.Force64BitPowerShell = false;
        var order = component.Descriptor.InstallOrder;

        Components.Insert(FindInsertIndex(target, order), component);
        MarkDirty();
        return component;
    }

    /// <summary>Adds a copy made with <see cref="ComponentCopy"/>: after the original in the same app, otherwise in the default order.</summary>
    public void InsertCopy(PackageComponent original, PackageComponent copy)
    {
        if (!Targets.Contains(copy.Target))
            throw new InvalidOperationException($"This package does not have a {copy.Target.DisplayName(true)}.");
        var index = original.Target == copy.Target ? Components.IndexOf(original) + 1 : 0;
        Components.Insert(index > 0 ? index : FindInsertIndex(copy.Target, copy.Descriptor.InstallOrder), copy);
        MarkDirty();
    }

    /// <summary>Within an app the catalog install order is used (installers first, scheduled tasks last).</summary>
    private int FindInsertIndex(AppTarget target, int order)
    {
        var lastLower = Components.FindLastIndex(c => c.Target == target && c.Descriptor.InstallOrder <= order);
        if (lastLower >= 0) return lastLower + 1;

        var firstOfApp = Components.FindIndex(c => c.Target == target);
        if (firstOfApp >= 0) return firstOfApp;

        // First component of this app: keep the list grouped by app in install order (System before User).
        NormalizeApps();
        var appOrder = Apps.Select(a => a.Target).ToList();
        var position = appOrder.IndexOf(target);
        var firstLater = Components.FindIndex(c => appOrder.IndexOf(c.Target) > position);
        return firstLater >= 0 ? firstLater : Components.Count;
    }

    public void RemoveComponent(PackageComponent component)
    {
        if (Components.Remove(component))
            MarkDirty();
    }

    /// <summary>Moves a component up (-1) or down (+1) within its own app.</summary>
    public bool MoveComponent(PackageComponent component, int direction)
    {
        var sameApp = Components.Where(c => c.Target == component.Target).ToList();
        var position = sameApp.IndexOf(component);
        var target = position + Math.Sign(direction);
        if (position < 0 || target < 0 || target >= sameApp.Count)
            return false;

        var swapWith = sameApp[target];
        var a = Components.IndexOf(component);
        var b = Components.IndexOf(swapWith);
        (Components[a], Components[b]) = (Components[b], Components[a]);
        MarkDirty();
        return true;
    }

    public IReadOnlyList<ValidationIssue> Validate()
    {
        NormalizeApps();
        var issues = new List<ValidationIssue>();

        if (string.IsNullOrWhiteSpace(Name))
            issues.Add(new(ValidationSeverity.Error, "Package name is required."));
        if (string.IsNullOrWhiteSpace(Version))
            issues.Add(new(ValidationSeverity.Error, "Package version is required."));
        if (Components.Count == 0)
            issues.Add(new(ValidationSeverity.Error, "The package has no components."));

        foreach (var target in Targets)
        {
            if (!GetComponents(target).Any())
                issues.Add(new(ValidationSeverity.Error, $"The {target.DisplayName(ShowArchitecture)} has no components."));
        }

        var duplicate = Targets.GroupBy(AppName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            issues.Add(new(ValidationSeverity.Error, $"Two Win32 apps are named \"{duplicate.Key}\". Each app needs its own name."));

        foreach (var component in Components)
        {
            if (!Targets.Contains(component.Target))
                issues.Add(new(ValidationSeverity.Error,
                    $"{component.Title} belongs to the {component.Target.DisplayName(true)}, which this package does not have.", component.Id));

            issues.AddRange(component.Validate());
        }

        return issues;
    }

    public void MarkDirty()
    {
        UpdateActionNumbers();
        IsDirty = true;
        ModifiedUtc = DateTime.UtcNow;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void UpdateActionNumbers()
    {
        var counters = new Dictionary<AppTarget, int>();
        foreach (var script in Components.OfType<Components.PowerShellScriptComponent>())
            script.Number = counters[script.Target] = counters.GetValueOrDefault(script.Target) + 1;
    }

    public void MarkSaved(string path)
    {
        FilePath = path;
        IsDirty = false;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
