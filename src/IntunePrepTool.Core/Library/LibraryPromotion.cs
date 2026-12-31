using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Library;

public enum PromotionState
{
    /// <summary>The package is not for this tenant.</summary>
    NotApplicable,
    UpToDate,
    Ready,
    Blocked
}

public enum PromotionStepKind
{
    /// <summary>The version is not in Intune yet: a new app, next to the existing ones.</summary>
    Publish,
    Keep,
    Add,

    /// <summary>The target has this version already, with other settings.</summary>
    Change,

    /// <summary>The target loses an older or newer version, since it gets this one.</summary>
    Remove,

    /// <summary>The new version supersedes this older one in Intune.</summary>
    Supersede
}

/// <param name="AppId">The app in Intune that changes, or that is superseded. Null = the app that <see cref="PromotionStepKind.Publish"/> makes.</param>
/// <param name="Before">The assignment as it is now, for a change or removal.</param>
public sealed record PromotionStep(PromotionStepKind Kind, string AppKey, string AppName, string Version, string? AppId = null, AppAssignment? Assignment = null, AppAssignment? Before = null)
{
    /// <summary>Only for <see cref="PromotionStepKind.Supersede"/>: Intune uninstalls the old version first.</summary>
    public bool Replace { get; init; }

    public string Text => Kind switch
    {
        PromotionStepKind.Publish => $"New app in Intune: {AppName} {Version}",
        PromotionStepKind.Keep => $"Stays: {AppName} {Version} for {Assignment!.Description}",
        PromotionStepKind.Add => $"Assign {AppName} {Version}: {Assignment!.Description}",
        PromotionStepKind.Change => $"Change {AppName} {Version}: {Before!.Description}  →  {Assignment!.Description}",
        PromotionStepKind.Supersede => $"Supersede {AppName} {Version}: {(Replace ? "Intune uninstalls it first" : "the new version installs over it")}",
        _ => $"Remove from {AppName} {Version}: {Before!.Description}"
    };
}

/// <param name="Blockers">Why nothing can be done here. While there is one, the steps are only for information.</param>
/// <param name="Notes">What stays, or what the user has to know. Does not block.</param>
public sealed record PromotionTenant(LibraryTenant Tenant, PromotionState State, IReadOnlyList<PromotionStep> Steps, IReadOnlyList<string> Blockers, IReadOnlyList<string> Notes);

/// <summary>What a rollout would do. Made from readings of a moment ago, so it has to be read again before anything is changed.</summary>
/// <param name="Revision">The revision of the library behind the plan.</param>
public sealed record PromotionPlan(LibraryEntry Package, LibraryVersion Version, LibraryZone Zone, LibraryAudience Audience, long Revision, IReadOnlyList<PromotionTenant> Tenants)
{
    /// <summary>How older versions are superseded: uninstalled first, or the new version installs over them.</summary>
    public bool Replace { get; init; } = true;
}

/// <summary>Everything that was read from one tenant for a plan.</summary>
/// <param name="Relations">Per app ID. An app that is missing here could not be read.</param>
/// <param name="Targets">The chosen groups, checked again.</param>
/// <param name="Problems">What prevents a rollout, such as a permission that is missing.</param>
public sealed record PromotionReading(Guid TenantId, IReadOnlyList<LibraryTenantApp> Apps, IReadOnlyDictionary<string, IReadOnlyList<AppRelation>> Relations,
    IReadOnlyList<LibraryTargetSet> Targets, IReadOnlyList<string> Problems)
{
    /// <summary>What the library knows about the detection of its versions, see <see cref="LibraryPackages.AcceptsNewer"/>.</summary>
    internal IReadOnlyDictionary<(string AppKey, string Version), bool> AcceptsNewer { get; init; } = new Dictionary<(string, string), bool>();

    /// <summary>For a tenant that could not be read at all.</summary>
    public static PromotionReading Failed(Guid tenantId, string problem) => new(tenantId, [], new Dictionary<string, IReadOnlyList<AppRelation>>(), [], [problem]);
}

/// <summary>
/// Works out what it takes to give one exact version to Test or Production in one zone. Reads only, and saves nothing: not in Intune and
/// not in the library.
/// </summary>
public static class LibraryPromotion
{
    /// <summary>Reads what a plan needs from one tenant. Read-only.</summary>
    public static async Task<PromotionReading> ReadAsync(LibrarySnapshot library, Guid packageId, Guid tenantId, IReadOnlyCollection<string> tenantNames,
        IntuneDirectory directory, IReadOnlyList<AssignmentFilter> filters, IReadOnlyList<string> missingPermissions, CancellationToken ct)
    {
        var sets = library.Targets.Where(t => t.PackageId == packageId && t.TenantId == tenantId).ToArray();
        var targets = await LibraryTargets.CheckAsync(sets, directory, ct).ConfigureAwait(false);
        var known = LibraryStatus.Known(library, packageId, tenantId, tenantNames);
        // Apps of an earlier rollout whose ID did not reach the library. Without this they would be made again.
        var origin = new System.Text.RegularExpressions.Regex($@"library: {packageId:D} [0-9a-f-]{{36}} (\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var earlier = (await directory.FindByNotesAsync($"library: {packageId:D} ", ct).ConfigureAwait(false)).Select(a => (a.App, a.Published, Key: origin.Match(a.Notes).Groups[1].Value)).Where(a => a.Key.Length > 0).ToArray();
        var problems = earlier.Where(a => !a.Published)
            .Select(a => $"{a.App} is in Intune without its content ({a.App.Id}). Wait until the upload is ready. If nobody is uploading it, delete it in Intune → Apps → Windows.").ToList();
        known = [.. known, .. earlier.Where(a => a.Published && !known.Any(k => k.AppId.Equals(a.App.Id, StringComparison.OrdinalIgnoreCase))).Select(a => (a.Key, a.App.Id))];
        var apps = await LibraryStatus.ReadAsync(packageId, tenantId, known, directory, filters, ct).ConfigureAwait(false);
        var relations = new Dictionary<string, IReadOnlyList<AppRelation>>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps.Where(a => a.Found))
            try { relations[app.AppId] = await directory.ReadRelationsAsync(app.AppId, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidDataException or GraphException) { } // the plan says so when it matters
        if (missingPermissions.Count > 0) problems.Insert(0, $"The app registration lacks permissions: {string.Join(", ", missingPermissions)}. Use Tenants → Update permissions.");
        return new(tenantId, apps, relations, targets, problems) { AcceptsNewer = LibraryPackages.AcceptsNewer(library, packageId) };
    }

    /// <param name="apps">The Win32 apps of exactly this version.</param>
    /// <param name="readings">One per tenant. A tenant without one is blocked.</param>
    public static PromotionPlan Plan(LibrarySnapshot library, Guid versionId, Guid zoneId, LibraryAudience audience,
        IReadOnlyList<PackageAppInfo> apps, IReadOnlyList<PromotionReading> readings, bool replace = true)
    {
        var version = library.Versions.FirstOrDefault(v => v.VersionId == versionId) ?? throw new LibraryStorageException(LibraryError.InvalidData, "This version is no longer in the library. Refresh and try again.");
        var zone = library.Zones.FirstOrDefault(z => z.ZoneId == zoneId) ?? throw new LibraryStorageException(LibraryError.InvalidData, "This zone is no longer in the library. Refresh and try again.");
        var entry = library.Summaries[version.PackageId];
        var available = LibraryTargets.Tenants(library, entry.PackageId).Where(t => t.ZoneId == zoneId).ToDictionary(t => t.Tenant.TenantId);
        var tenants = library.Tenants.Where(t => t.Zones.Contains(zoneId)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(tenant =>
        {
            PromotionTenant Only(PromotionState state, string reason) => new(tenant, state, [], state == PromotionState.Blocked ? [reason] : [], state == PromotionState.Blocked ? [] : [reason]);
            if (!available.TryGetValue(tenant.TenantId, out var known)) return Only(PromotionState.NotApplicable, $"This package is only for {entry.Organization}.");
            if (known.OwnVariant is { } variant) return Only(PromotionState.NotApplicable, $"{tenant.Organization} has its own variant: {variant}. Promote that one for this tenant.");
            if (readings.FirstOrDefault(r => r.TenantId == tenant.TenantId) is not { } reading) return Only(PromotionState.Blocked, "This tenant was not read.");
            if (reading.Problems.Count > 0) return new(tenant, PromotionState.Blocked, [], reading.Problems, []);
            return Tenant(library, version, tenant, zoneId, audience, apps, reading, replace);
        }).ToArray();
        return new(entry, version, zone, audience, library.Revision, tenants) { Replace = replace };
    }

    private static PromotionTenant Tenant(LibrarySnapshot library, LibraryVersion version, LibraryTenant tenant, Guid zoneId, LibraryAudience audience,
        IReadOnlyList<PackageAppInfo> apps, PromotionReading reading, bool replace)
    {
        // The groups as the tenant has them now, not as they were when somebody chose them.
        library = library with { Targets = [.. library.Targets.Where(t => t.PackageId != version.PackageId || t.TenantId != tenant.TenantId), .. reading.Targets] };
        var keys = apps.Select(a => a.Key).ToArray();
        var blockers = new List<string>(LibraryTargets.Blockers(library, version.PackageId, tenant.TenantId, zoneId, audience, apps));
        var notes = new List<string>();
        var steps = new List<PromotionStep>();

        AppAssignment[] Wanted(string key) => LibraryTargets.Effective(library, version.PackageId, tenant.TenantId, zoneId, audience, apps, key)?.Items ?? [];
        var needed = new HashSet<string>(keys.Where(k => Wanted(k).Length > 0), StringComparer.OrdinalIgnoreCase);
        for (var added = true; added;)
            added = apps.Where(a => needed.Contains(a.Key)).SelectMany(a => a.DependsOn).Where(d => keys.Contains(d, StringComparer.OrdinalIgnoreCase)).ToArray().Aggregate(false, (any, key) => needed.Add(key) || any);

        // Older versions can have another set of apps, for example 32-bit instead of 64-bit, or a User app that is gone now.
        var dropped = reading.Apps.Where(a => a.Found && !keys.Contains(a.AppKey, StringComparer.OrdinalIgnoreCase)).ToArray();
        InstallContext? Context(string key) => AppTarget.TryParse(key, out var parsed) ? parsed.Context : null;
        // The first app with an assignment in the same place on the device supersedes them.
        string? Heir(LibraryTenantApp old) => keys.FirstOrDefault(k => Context(k) is { } context && context == Context(old.AppKey) && Wanted(k).Any(a => !a.Exclude));

        // The groups move to the new version. True when the old app loses something.
        bool TakeOver(LibraryTenantApp old, string name, AppAssignment[] reach)
        {
            var included = reach.Where(a => !a.Exclude).ToArray();
            var before = steps.Count;
            foreach (var item in old.Assignments!)
            {
                if (item.Exclude) continue;
                if (included.Any(a => LibraryTargets.Identity(a) == LibraryTargets.Identity(item)))
                {
                    if (item.FromPolicySet) blockers.Add($"{item.TargetText} gets {name} {old.Version} from a policy set. Remove it there first.");
                    else steps.Add(new(PromotionStepKind.Remove, old.AppKey, name, old.Version ?? "without a version", old.AppId, Before: item));
                    continue;
                }
                if (item.Intent == AssignmentIntent.Uninstall) continue;
                // Whether two groups share members cannot be seen here. That everyone includes a group is certain.
                foreach (var both in included.Where(a => Overlap(a, item) && !Excludes(old.Assignments, a) && !Excludes(reach, item)))
                    blockers.Add($"{both.TargetText} would get two versions: {name} {old.Version} is assigned to {item.TargetText}. Exclude the group on one of the two first.");
                notes.Add($"{name} {old.Version} stays for {item.TargetText}.");
            }
            if (steps.Count == before) return false;
            if (Value(old.Version) > Value(version.Version))
                notes.Add($"{version.Version} is older than {old.Version}, which these groups have now. Whether the installer can go back to an older version is not known.");
            return true;
        }

        foreach (var (key, name, dependsOn) in apps)
        {
            var wanted = Wanted(key).DistinctBy(LibraryTargets.Identity).ToArray();
            if (!needed.Contains(key))
            {
                notes.Add($"{name} gets no assignment and no other app needs it, so it is left out.");
                notes.AddRange(reading.Apps.Where(a => a.Found && a.AppKey.Equals(key, StringComparison.OrdinalIgnoreCase)).SelectMany(a => (a.Assignments ?? []).Where(x => !x.Exclude).Select(x => $"{name} {a.Version} stays for {x.TargetText}.")));
                continue;
            }
            // An older version of a dependency can still have the groups from the time when every app was assigned.
            var reach = wanted.Concat(Dependents(apps, key).SelectMany(Wanted)).DistinctBy(LibraryTargets.Identity).ToArray();
            if (wanted.Length == 0) notes.Add($"{name} gets no assignment. Intune installs it for {string.Join(" and ", LibraryTargets.NeededBy(apps, key).Select(a => a.Name))}, which depends on it.");
            var found = reading.Apps.Where(a => a.Found && a.AppKey.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.FirstOrDefault(a => a.Assignments is null) is { } unread)
            {
                blockers.Add($"The assignments of {unread.Name} {unread.Version} could not be read completely.");
                continue;
            }
            var same = found.Where(a => LibraryStore.Same(a.Version, version.Version)).ToArray();
            if (same.Length > 1)
            {
                blockers.Add($"Intune has {same.Length} apps of {name} with version {version.Version}. It is not clear which one to use.");
                continue;
            }
            var target = same.SingleOrDefault();
            if (wanted.Length == 0 && target?.Assignments is { Length: > 0 } extra)
                notes.Add($"{name} {version.Version} has assignments of its own in Intune ({string.Join(", ", extra.Select(a => a.TargetText).Distinct())}). They stay, but it does not need them.");
            var at = steps.Count + (target is null ? 1 : 0);
            if (target is null) steps.Add(new(PromotionStepKind.Publish, key, name, version.Version));
            else if (!reading.Relations.TryGetValue(target.AppId, out var relations))
                blockers.Add($"The relationships of {target.Name} {target.Version} could not be read.");
            else
            {
                foreach (var other in dependsOn.Where(d => keys.Contains(d, StringComparer.OrdinalIgnoreCase)))
                    if (!relations.Any(r => !r.Supersedes && reading.Apps.Any(a => a.AppKey.Equals(other, StringComparison.OrdinalIgnoreCase) && LibraryStore.Same(a.Version, version.Version) && a.AppId.Equals(r.TargetId, StringComparison.OrdinalIgnoreCase))))
                        blockers.Add($"{target.Name} {target.Version} needs {apps.First(a => a.Key.Equals(other, StringComparison.OrdinalIgnoreCase)).Name} {version.Version}, but that dependency is not set in Intune. Set it there first.");
                string Named(AppRelation relation) => reading.Apps.FirstOrDefault(a => a.AppId.Equals(relation.TargetId, StringComparison.OrdinalIgnoreCase)) is { Name: { } known } app ? $"{known} {app.Version}" : relation.Name;
                foreach (var known in relations.Where(r => r.Replace).SelectMany(r => reading.Apps.Where(a => a.AppId.Equals(r.TargetId, StringComparison.OrdinalIgnoreCase))))
                    if (reading.AcceptsNewer.GetValueOrDefault(LibraryPackages.Of(known.AppKey, known.Version)))
                        notes.Add($"In Intune, {version.Version} uninstalls {known.Version} first, but the detection of {known.Version} also accepts newer versions. Intune could remove {version.Version} again. Set Uninstall previous version to No there.");
                notes.AddRange(relations.Select(r => r.Supersedes ? $"{target.Name} {target.Version} already supersedes {Named(r)} in Intune." : $"{target.Name} {target.Version} also installs {Named(r)}."));
            }

            foreach (var item in wanted)
            {
                PromotionStep Step(PromotionStepKind kind, AppAssignment? before = null) => new(kind, key, name, version.Version, target?.AppId, item, before);
                var now = (target?.Assignments ?? []).Where(a => LibraryTargets.Identity(a) == LibraryTargets.Identity(item)).ToArray();
                if (now.Length > 1) blockers.Add($"{item.TargetText} has several assignments of {name} {version.Version}. Solve that in Intune first.");
                else if (now.Length == 0) steps.Add(Step(PromotionStepKind.Add));
                else if (Settings(now[0]) == Settings(item)) steps.Add(Step(PromotionStepKind.Keep, now[0]));
                else if (item.Exclude && !now[0].Exclude)
                    // One app for both audiences and for every zone: a group that gets it elsewhere cannot be excluded at the same time.
                    notes.Add($"{item.TargetText} stays included: it has {name} {version.Version} already, for {(audience == LibraryAudience.Production ? "Test" : "Production")} or for another zone.");
                else if (now[0].FromPolicySet) blockers.Add($"{item.TargetText} gets {name} {version.Version} from a policy set, with other settings. Change it there.");
                else steps.Add(Step(PromotionStepKind.Change, now[0]));
            }

            // Only with an assignment: Intune ignores the supersedence of an app that has none, and a dependency installs over the old one.
            if (wanted.Any(a => !a.Exclude))
            {
                var superseded = Superseded(found.Where(a => a != target).Concat(dropped.Where(d => Heir(d) == key)).Where(a => Value(a.Version) < Value(version.Version)), target, reading, notes);
                if (target is null || steps.Skip(at).Any(s => s.Kind != PromotionStepKind.Keep))
                {
                    // Uninstalling is only right when the old app is gone for Intune after the update. Otherwise it would go on removing it.
                    bool? Newer(LibraryTenantApp old) => reading.AcceptsNewer.TryGetValue(LibraryPackages.Of(old.AppKey, old.Version), out var newer) ? newer : null;
                    steps.InsertRange(at, superseded.Select(old => new PromotionStep(PromotionStepKind.Supersede, key, keys.Contains(old.AppKey, StringComparer.OrdinalIgnoreCase) ? name : old.Name ?? name, old.Version!, old.AppId) { Replace = replace && Newer(old) != true }));
                    if (replace)
                        foreach (var old in superseded)
                            if (Newer(old) is not { } newer) notes.Add($"{old.Version} is not in the library, so its detection is not known. When that also accepts newer versions, choose Install over it.");
                            else if (newer) notes.Add($"{old.Version} is not uninstalled first: its detection also accepts newer versions, so Intune would keep seeing it and could remove {version.Version} again.");
                }
                else notes.AddRange(superseded.Select(old => $"{name} {version.Version} does not supersede {old.Version} in Intune. Set it there when you want that."));
            }

            foreach (var old in found.Where(a => a != target)) TakeOver(old, name, reach);
        }
        // What an older version had and this one has not. Without this it would stay assigned next to the new version.
        var everyone = needed.SelectMany(Wanted).DistinctBy(LibraryTargets.Identity).ToArray();
        foreach (var old in dropped)
        {
            var name = old.Name ?? old.AppKey;
            if (old.Assignments is null)
            {
                blockers.Add($"The assignments of {name} {old.Version} could not be read completely.");
                continue;
            }
            if (TakeOver(old, name, everyone))
                notes.Add($"{name} {old.Version} ({old.AppKey}) is not part of {version.Version}. It loses these groups" + (steps.Any(s => s.Kind == PromotionStepKind.Supersede && s.AppId == old.AppId) ? "." : ", but stays on devices that have it."));
        }
        if (blockers.Count > 0) return new(tenant, PromotionState.Blocked, steps, blockers.Distinct().ToArray(), notes.Distinct().ToArray());
        var upToDate = steps.All(s => s.Kind == PromotionStepKind.Keep);
        return new(tenant, upToDate ? PromotionState.UpToDate : PromotionState.Ready, steps, [], notes.Distinct().ToArray());
    }

    /// <summary>The apps that need this one, also through others.</summary>
    private static IEnumerable<string> Dependents(IReadOnlyList<PackageAppInfo> apps, string key)
    {
        var found = new List<string>();
        for (var open = new Queue<string>([key]); open.TryDequeue(out var next);)
            foreach (var app in LibraryTargets.NeededBy(apps, next).Where(a => !found.Contains(a.Key)))
            {
                found.Add(app.Key);
                open.Enqueue(app.Key);
            }
        return found;
    }

    /// <summary>Intune: the app itself and ten others, also those that are only reached through another one.</summary>
    private const int MaxSuperseded = 10;

    /// <summary>The older versions that the new one has to name. What an older version supersedes already is superseded with it.</summary>
    private static List<LibraryTenantApp> Superseded(IEnumerable<LibraryTenantApp> older, LibraryTenantApp? target, PromotionReading reading, List<string> notes)
    {
        var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Reach(string id)
        {
            foreach (var next in reading.Relations.GetValueOrDefault(id)?.Where(r => r.Supersedes) ?? [])
                if (reached.Add(next.TargetId)) Reach(next.TargetId);
        }
        if (target is not null) Reach(target.AppId);
        var result = new List<LibraryTenantApp>();
        foreach (var old in older.OrderByDescending(a => Value(a.Version)).ThenBy(a => a.AppId, StringComparer.Ordinal))
        {
            if (reached.Contains(old.AppId)) continue;
            var before = reached.ToArray();
            reached.Add(old.AppId);
            Reach(old.AppId);
            // An older app that supersedes this one was linked by hand. Intune does not accept a circle.
            if (reached.Count <= MaxSuperseded && (target is null || !reached.Contains(target.AppId)))
            {
                result.Add(old);
                continue;
            }
            reached = new(before, StringComparer.OrdinalIgnoreCase);
            notes.Add($"{old.Name} {old.Version} is not superseded: Intune allows {MaxSuperseded} older apps, or the two are linked the other way around. Delete versions in Intune that nobody uses any more.");
        }
        return result;
    }

    /// <summary>The same for two proposals that do the same and tell the user the same.</summary>
    internal static string Fingerprint(PromotionTenant tenant) => string.Join('\n',
        [$"{tenant.State}", .. tenant.Steps.Select(s => $"{s.Kind}|{s.AppKey}|{s.Version}|{s.AppId}|{s.Text}|{Whole(s.Assignment)}|{Whole(s.Before)}"), .. tenant.Blockers, .. tenant.Notes]);

    private static string Whole(AppAssignment? a) => a is null ? "" : $"{LibraryTargets.Identity(a)} {Settings(a)}";

    private static bool Everyone(AppAssignment item) => item.Target is AssignmentTargetKind.AllDevices or AssignmentTargetKind.AllUsers;

    /// <summary>True only when it is certain. A filter can make everyone smaller, but it still asks for a look.</summary>
    private static bool Overlap(AppAssignment a, AppAssignment b) => a.Intent != AssignmentIntent.Uninstall && (Everyone(a) || Everyone(b));

    private static bool Excludes(IEnumerable<AppAssignment> list, AppAssignment group) => group.IsGroup && list.Any(a => a.Exclude && LibraryTargets.Identity(a) == LibraryTargets.Identity(group));

    private static Version Value(string? version) => ToolVersion.TryParse(version)?.Value ?? new Version(0, 0, 0, 0);

    /// <summary>The settings that this app can set. Users or devices is only a name for a group: Intune does not know the difference.</summary>
    private static (bool, AssignmentIntent, string?, AssignmentFilterMode, AssignmentNotifications, bool, bool, DateTime?, DateTime?, (int?, int?, int?)) Settings(AppAssignment a) =>
        a.Exclude ? (true, a.Intent, null, default, default, false, false, null, null, default)
            : (false, a.Intent, a.FilterId?.ToLowerInvariant(), a.FilterId is null ? default : a.FilterMode, a.Notifications, a.Foreground, a.DeviceTime, a.AvailableFrom, a.Deadline,
                (a.RestartGrace, a.RestartCountdown, a.RestartSnooze));
}
