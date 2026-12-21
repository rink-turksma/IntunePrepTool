using System.Collections.Concurrent;
using System.Text;

namespace IntunePrepTool.Core.Prerequisites;

public sealed record PrerequisiteSummary(int Total, int Ready, int MissingRequired, int MissingOther, int Updates, bool IsChecking)
{
    public bool AllRequiredReady => MissingRequired == 0;
    public int ActionCount => MissingRequired + MissingOther + Updates;
}

public sealed record InstallPlan(IReadOnlyList<InstallStep> Steps, IReadOnlyList<ModuleRequirement> Modules, IReadOnlyList<string> Skipped)
{
    public bool IsEmpty => Steps.Count == 0;
    public bool NeedsAdmin => Steps.Any(s => s.RequiresAdmin);
}

public sealed record InstallResult(bool Success, bool Cancelled, IReadOnlyList<string> Failures);

/// <summary>
/// Checks all prerequisites (in parallel) and installs/updates a selection of them.
/// All PowerShell work that needs admin rights is combined into one elevated run, so the user
/// sees at most one UAC prompt, and Graph modules are always installed at one aligned version.
/// </summary>
public sealed class PrerequisiteService
{
    private readonly ConcurrentDictionary<string, PrerequisiteStatus> _statuses = new();
    private readonly Func<PrerequisiteContext> _contextFactory;
    private readonly PowerShellRunner _runner;
    private int _busy;

    public PrerequisiteService(IReadOnlyList<IPrerequisite> items, Func<PrerequisiteContext> contextFactory, PowerShellRunner? runner = null)
    {
        Items = items;
        _contextFactory = contextFactory;
        _runner = runner ?? new PowerShellRunner();
        foreach (var item in items)
            _statuses[item.Info.Id] = PrerequisiteStatus.NotChecked;
    }

    public IReadOnlyList<IPrerequisite> Items { get; }

    /// <summary>Raised (on a background thread) when the status of an item changes. Argument: item id.</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>Raised (on a background thread) when a check or install starts or ends.</summary>
    public event EventHandler? BusyChanged;

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    public DateTime? LastCheckedUtc { get; private set; }

    public PrerequisiteStatus GetStatus(string id) => _statuses.TryGetValue(id, out var s) ? s : PrerequisiteStatus.NotChecked;

    public IPrerequisite Get(string id) => Items.First(i => i.Info.Id == id);

    public PrerequisiteSummary Summary
    {
        get
        {
            var statuses = Items.Select(i => (i.Info, Status: GetStatus(i.Info.Id))).ToList();
            return new PrerequisiteSummary(
                statuses.Count,
                statuses.Count(s => s.Status.IsInstalled && s.Status.State != PrerequisiteState.UpdateAvailable),
                statuses.Count(s => s.Info.Level == PrerequisiteLevel.Required && s.Status.State == PrerequisiteState.Missing),
                statuses.Count(s => s.Info.Level == PrerequisiteLevel.Recommended && s.Status.State == PrerequisiteState.Missing),
                statuses.Count(s => s.Info.Level != PrerequisiteLevel.Optional && s.Status.State == PrerequisiteState.UpdateAvailable),
                statuses.Any(s => s.Status.State == PrerequisiteState.Checking));
        }
    }

    /// <summary>Required and recommended items that are missing or outdated: what "Install all" does.</summary>
    public IReadOnlyList<string> RecommendedActions =>
        Items.Where(i => i.Info.Level != PrerequisiteLevel.Optional && GetStatus(i.Info.Id).NeedsAction)
            .Select(i => i.Info.Id).ToList();

    public async Task CheckAllAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        BusyChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            await CheckCoreAsync(Items, ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            BusyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task CheckCoreAsync(IEnumerable<IPrerequisite> items, CancellationToken ct)
    {
        var context = _contextFactory();
        var list = items.ToList();
        foreach (var item in list)
            SetStatus(item.Info.Id, PrerequisiteStatus.Checking);

        await Task.WhenAll(list.Select(async item =>
        {
            PrerequisiteStatus status;
            try
            {
                status = await Task.Run(() => item.CheckAsync(context, ct), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                status = PrerequisiteStatus.NotChecked;
            }
            catch (Exception ex)
            {
                status = new PrerequisiteStatus(PrerequisiteState.Error, Detail: ex.Message);
            }
            SetStatus(item.Info.Id, status);
        })).ConfigureAwait(false);

        ApplyVersionGroups();
        LastCheckedUtc = DateTime.UtcNow;
    }

    /// <summary>Modules in one version group (Microsoft Graph) must have the same version; flag the ones behind.</summary>
    private void ApplyVersionGroups()
    {
        foreach (var group in Items.OfType<PowerShellModulePrerequisite>().Where(m => m.Info.VersionGroup is not null).GroupBy(m => m.Info.VersionGroup))
        {
            var target = GroupTarget(group);
            if (target is null) continue;

            foreach (var module in group)
            {
                var status = GetStatus(module.Info.Id);
                if (status.InstalledVersion is { } installed && installed < target && status.State is PrerequisiteState.UpToDate or PrerequisiteState.Installed)
                {
                    SetStatus(module.Info.Id, status with
                    {
                        State = PrerequisiteState.UpdateAvailable,
                        LatestVersion = target,
                        Detail = $"Behind the other {group.Key} modules ({target}); they are kept at the same version."
                    });
                }
            }
        }
    }

    private ToolVersion? GroupTarget(IEnumerable<IPrerequisite> group) =>
        group.Select(m => GetStatus(m.Info.Id))
            .Select(s => s.LatestVersion ?? s.InstalledVersion)
            .Where(v => v is not null)
            .Max();

    public InstallPlan BuildPlan(IEnumerable<string> ids)
    {
        var context = _contextFactory();
        var selected = ids.Distinct().Select(Get).ToList();
        var steps = new List<InstallStep>();
        var modules = new Dictionary<string, ModuleRequirement>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<string>();

        foreach (var item in selected.OrderBy(i => i.InstallOrder))
        {
            var status = GetStatus(item.Info.Id);

            if (item is PowerShellModulePrerequisite module)
            {
                if (module.Info.VersionGroup is { } groupName)
                {
                    // Install the whole group at one version, so the Graph modules never get mixed versions.
                    var group = Items.OfType<PowerShellModulePrerequisite>().Where(m => m.Info.VersionGroup == groupName).ToList();
                    var target = GroupTarget(group);
                    foreach (var member in group)
                    {
                        var memberStatus = GetStatus(member.Info.Id);
                        if (target is null || memberStatus.InstalledVersion is null || memberStatus.InstalledVersion < target)
                            modules[member.ModuleName] = new ModuleRequirement(member.ModuleName, target);
                    }
                }
                else
                {
                    modules[module.ModuleName] = new ModuleRequirement(module.ModuleName, status.LatestVersion);
                }
                continue;
            }

            var step = item.CreateInstallStep(status, context);
            if (step is null)
                skipped.Add(item.Info.Name);
            else
                steps.Add(step);
        }

        if (modules.Count > 0)
        {
            var requirements = modules.Values.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
            steps.Add(new PowerShellInstallStep(
                $"Install / update PowerShell modules ({string.Join(", ", requirements.Select(r => r.Name))})",
                RequiresAdmin: context.ModuleScope == ModuleInstallScope.AllUsers,
                Order: 30,
                Script: PowerShellScripts.InstallModules(requirements, context.ModuleScope)));
        }

        return new InstallPlan(steps.OrderBy(s => s.Order).ToList(), modules.Values.ToList(), skipped);
    }

    public async Task<InstallResult> InstallAsync(IEnumerable<string> ids, IProgress<string> log, CancellationToken ct = default)
    {
        var idList = ids.ToList();
        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return new InstallResult(false, false, ["Another check or installation is running."]);
        BusyChanged?.Invoke(this, EventArgs.Empty);

        var failures = new List<string>();
        var cancelled = false;
        try
        {
            var plan = BuildPlan(idList);
            var context = _contextFactory();

            foreach (var name in plan.Skipped)
                log.Report($"{name} cannot be installed automatically.");

            // 1. In-process steps (downloads into the tools folder, no admin needed).
            foreach (var step in plan.Steps.OfType<DirectInstallStep>())
            {
                log.Report($">> {step.Title}");
                try
                {
                    await step.Run(log, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(step.Title);
                    log.Report($"FAILED: {step.Title}: {ex.Message}");
                }
            }

            // 2. PowerShell steps: one run without elevation, one elevated run (single UAC prompt).
            var psSteps = plan.Steps.OfType<PowerShellInstallStep>().ToList();
            var groups = new List<(bool Elevated, List<PowerShellInstallStep> Steps)>();
            if (context.IsElevated)
            {
                groups.Add((false, psSteps));
            }
            else
            {
                groups.Add((false, psSteps.Where(s => !s.RequiresAdmin).ToList()));
                groups.Add((true, psSteps.Where(s => s.RequiresAdmin).ToList()));
            }

            foreach (var (elevated, steps) in groups.Where(g => g.Steps.Count > 0))
            {
                if (elevated)
                    log.Report("Requesting administrator approval (one prompt for all steps)...");

                var result = await _runner.RunAsync(PowerShellScripts.Compose(steps), elevated, log, ct).ConfigureAwait(false);
                if (result.Cancelled)
                {
                    cancelled = true;
                    failures.AddRange(steps.Select(s => s.Title));
                }
                else if (!result.Success)
                {
                    failures.AddRange(steps.Where(s => result.Output.Contains($"FAILED: {s.Title}", StringComparison.Ordinal)).Select(s => s.Title));
                    if (failures.Count == 0) failures.Add("PowerShell");
                }
            }

            log.Report("Checking again...");
            await CheckCoreAsync(Items, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            BusyChanged?.Invoke(this, EventArgs.Empty);
        }

        return new InstallResult(failures.Count == 0 && !cancelled, cancelled, failures);
    }

    private void SetStatus(string id, PrerequisiteStatus status)
    {
        _statuses[id] = status;
        StatusChanged?.Invoke(this, id);
    }
}

/// <summary>PowerShell snippets used by the installer.</summary>
public static class PowerShellScripts
{
    /// <summary>
    /// Helper available to every step: installs a module from the PowerShell Gallery (exact version
    /// or latest). Works with the old PowerShellGet 1.0.0.1 that ships with Windows.
    /// </summary>
    public const string Header = """
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        $script:IptFailed = 0
        $script:IptPrepared = $false

        function Initialize-IptGallery([string]$Scope) {
            if ($script:IptPrepared) { return }
            if (-not (Get-PackageProvider -ListAvailable -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq 'NuGet' -and $_.Version -ge [version]'2.8.5.201' })) {
                Write-Output 'Installing NuGet package provider...'
                Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope $Scope -Force | Out-Null
            }
            if (-not (Get-PSRepository -Name PSGallery -ErrorAction SilentlyContinue)) {
                Register-PSRepository -Default
            }
            $script:IptPrepared = $true
        }

        function Install-IptModule([string]$Name, [string]$Version, [string]$Scope) {
            Initialize-IptGallery -Scope $Scope
            $params = @{ Name = $Name; Repository = 'PSGallery'; Scope = $Scope; Force = $true; ErrorAction = 'Stop' }
            if ($Version) { $params.RequiredVersion = $Version }
            $cmd = Get-Command Install-Module
            if ($cmd.Parameters.ContainsKey('AllowClobber')) { $params.AllowClobber = $true }
            if ($cmd.Parameters.ContainsKey('SkipPublisherCheck')) { $params.SkipPublisherCheck = $true }
            $label = if ($Version) { "$Name $Version" } else { "$Name (latest)" }
            Write-Output "Installing $label for $Scope..."
            Install-Module @params
            Write-Output "  OK: $label"
        }
        """;

    public static string InstallModules(IEnumerable<ModuleRequirement> modules, ModuleInstallScope scope)
    {
        var sb = new StringBuilder();
        foreach (var module in modules)
        {
            var version = module.Version is null ? "''" : Safe.Quote(module.Version.Text);
            sb.AppendLine($"Install-IptModule -Name {Safe.Quote(module.Name)} -Version {version} -Scope {scope}");
        }
        return sb.ToString();
    }

    /// <summary>Combines steps into one script; a failing step does not stop the others.</summary>
    public static string Compose(IEnumerable<PowerShellInstallStep> steps)
    {
        var sb = new StringBuilder(Header).AppendLine();
        foreach (var step in steps)
        {
            var title = step.Title.Replace("'", "''");
            sb.AppendLine($"Write-Output ''");
            sb.AppendLine($"Write-Output '>> {title}'");
            sb.AppendLine("try {");
            sb.AppendLine(step.Script);
            sb.AppendLine("}");
            sb.AppendLine($"catch {{ Write-Output ('FAILED: {title}: ' + $_.Exception.Message); $script:IptFailed++ }}");
        }
        sb.AppendLine("if ($script:IptFailed -gt 0) { throw \"$($script:IptFailed) step(s) failed.\" }");
        sb.AppendLine("Write-Output 'All steps completed.'");
        return sb.ToString();
    }
}
