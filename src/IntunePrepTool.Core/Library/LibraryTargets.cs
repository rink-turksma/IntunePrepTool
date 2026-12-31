using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Library;

public enum LibraryAudience { Test, Production }

/// <summary>One Win32 app of a package, in install order.</summary>
/// <param name="DependsOn">Keys of the apps that Intune installs first.</param>
public sealed record PackageAppInfo(string Key, string Name, string[] DependsOn);

/// <summary>Assignments of one package for Test or Production in one zone of a tenant.</summary>
/// <param name="AppKey">Null = for the package: the apps that no other app depends on. Otherwise only for that Win32 app, instead of the general ones.</param>
/// <param name="CheckedUtc">When the tenant last confirmed the groups and filters.</param>
/// <param name="Missing">IDs of groups and filters that the tenant did not have at that moment.</param>
/// <param name="ZoneId">Null only for a tenant that has no zone yet.</param>
public sealed record LibraryTargetSet(Guid PackageId, Guid TenantId, LibraryAudience Audience, string? AppKey, AppAssignment[] Items,
    DateTime? CheckedUtc = null, string[]? Missing = null, Guid? ZoneId = null);

/// <param name="OwnVariant">Name of the variant that the organization of this tenant uses instead of the shared package.</param>
/// <param name="ZoneId">One of the zones of the tenant. Null = it has none.</param>
public sealed record PackageTenant(LibraryTenant Tenant, string? OwnVariant, Guid? ZoneId = null);

/// <summary>Which groups get a package: per tenant, per zone of that tenant, and for Test and Production. Only the plan: nothing here writes to Intune.</summary>
public static class LibraryTargets
{
    /// <summary>
    /// Tenants that can get this package, once for every zone they are in, in the order of the zones. A package of one organization is only for its own tenants. A tenant
    /// whose organization has its own variant never gets the shared package by itself, so it is listed with that variant.
    /// </summary>
    public static IReadOnlyList<PackageTenant> Tenants(LibrarySnapshot library, Guid packageId)
    {
        if (!library.Summaries.TryGetValue(packageId, out var entry)) return [];
        var variants = library.Variants.Where(v => v.Value == packageId).Select(v => library.Summaries.GetValueOrDefault(v.Key)).OfType<LibraryEntry>().ToArray();
        var order = library.Zones.Select((z, i) => (z.ZoneId, i)).ToDictionary(z => z.ZoneId, z => z.i);
        return library.Tenants
            .Where(t => entry.Organization == null || LibraryStore.Same(entry.Organization, t.Organization))
            .SelectMany(t =>
            {
                var own = entry.Organization != null || t.Organization == null ? null : variants.FirstOrDefault(v => LibraryStore.Same(v.Organization, t.Organization))?.Name;
                return (t.Zones.Count == 0 ? [null] : t.Zones.Select(z => (Guid?)z)).Select(z => new PackageTenant(t, own, z));
            })
            .OrderBy(t => t.ZoneId is { } zone ? order[zone] : int.MaxValue).ThenBy(t => t.Tenant.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>The apps that need this one, directly. When there are any, Intune installs it for them and it needs no assignment.</summary>
    public static IReadOnlyList<PackageAppInfo> NeededBy(IReadOnlyList<PackageAppInfo> apps, string appKey) =>
        [.. apps.Where(a => Key(a.Key) != Key(appKey) && a.DependsOn.Any(d => Key(d) == Key(appKey)))];

    /// <summary>The apps that get the groups of the package: the last of every chain.</summary>
    public static IReadOnlyList<PackageAppInfo> Last(IReadOnlyList<PackageAppInfo> apps) => [.. apps.Where(a => NeededBy(apps, a.Key).Count == 0)];

    /// <summary>
    /// What an app is assigned to: its own set, otherwise the one of the package. A dependency only has what was chosen for that app
    /// itself. Null = nothing.
    /// </summary>
    public static LibraryTargetSet? Effective(LibrarySnapshot library, Guid packageId, Guid tenantId, Guid? zoneId, LibraryAudience audience, IReadOnlyList<PackageAppInfo> apps, string appKey) =>
        Find(library, packageId, tenantId, zoneId, audience, appKey) ?? (NeededBy(apps, appKey).Count > 0 ? null : Find(library, packageId, tenantId, zoneId, audience, null));

    /// <summary>Exactly the set of this app, or with null the one of the package.</summary>
    public static LibraryTargetSet? Find(LibrarySnapshot library, Guid packageId, Guid tenantId, Guid? zoneId, LibraryAudience audience, string? appKey) =>
        library.Targets.FirstOrDefault(t => t.PackageId == packageId && t.TenantId == tenantId && t.ZoneId == zoneId && t.Audience == audience && Key(t.AppKey) == Key(appKey));

    /// <summary>Saves a set. An app with an empty set gets no assignment of its own. An empty set for all apps is removed.</summary>
    public static LibrarySnapshot Set(LibraryLocation library, LibraryTargetSet set, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        var places = Tenants(draft.Current, set.PackageId).Where(t => t.Tenant.TenantId == set.TenantId).ToArray();
        if (places.Length == 0) throw new LibraryStorageException(LibraryError.InvalidData, "This package is not available for this tenant. Refresh and try again.");
        // Without a zone it is only clear when there is no choice.
        if (set.ZoneId is null && places.Length == 1) set = set with { ZoneId = places[0].ZoneId };
        if (places.FirstOrDefault(t => t.ZoneId == set.ZoneId) is not { } tenant)
            throw new LibraryStorageException(LibraryError.InvalidData, "This tenant is not in that zone any more. Refresh and try again.");
        if (tenant.OwnVariant is { } variant)
            throw new LibraryStorageException(LibraryError.InvalidData, $"{tenant.Tenant.Organization} has its own variant, {variant}. Choose the groups there.");
        if (Problems(set.Items).FirstOrDefault() is { } problem) throw new LibraryStorageException(LibraryError.InvalidData, problem);
        var value = set with { AppKey = string.IsNullOrWhiteSpace(set.AppKey) ? null : set.AppKey.Trim(), Items = set.Items.Select(a => a.Clone()).ToArray() };
        var index = draft.Targets.FindIndex(t => t.PackageId == set.PackageId && t.TenantId == set.TenantId && t.ZoneId == set.ZoneId && t.Audience == set.Audience && Key(t.AppKey) == Key(set.AppKey));
        if (value is { AppKey: null, Items.Length: 0 })
        {
            if (index >= 0) draft.Targets.RemoveAt(index);
        }
        else if (index >= 0) draft.Targets[index] = value;
        else draft.Targets.Add(value);
    });

    /// <summary>The app follows the set for all apps again.</summary>
    public static LibrarySnapshot Follow(LibraryLocation library, Guid packageId, Guid tenantId, Guid? zoneId, LibraryAudience audience, string appKey, LibraryWriter? writer = null) =>
        LibraryStore.Change(library, writer, draft => draft.Targets.RemoveAll(t => t.PackageId == packageId && t.TenantId == tenantId && t.ZoneId == zoneId && t.Audience == audience &&
            t.AppKey != null && Key(t.AppKey) == Key(appKey)));

    /// <summary>
    /// Saves the outcome of <see cref="CheckAsync"/> for every set of this package in this tenant. A set that changed in the meantime
    /// keeps its own state.
    /// </summary>
    public static LibrarySnapshot SaveCheck(LibraryLocation library, IReadOnlyList<LibraryTargetSet> before, IReadOnlyList<LibraryTargetSet> after, LibraryWriter? writer = null) =>
        LibraryStore.Change(library, writer, draft =>
        {
            for (var i = 0; i < before.Count; i++)
            {
                var index = draft.Targets.FindIndex(t => (t.PackageId, t.TenantId, t.ZoneId, t.Audience, Key(t.AppKey)) == (before[i].PackageId, before[i].TenantId, before[i].ZoneId, before[i].Audience, Key(before[i].AppKey)));
                if (index >= 0 && Targets(draft.Targets[index]).SequenceEqual(Targets(before[i]))) draft.Targets[index] = after[i];
            }
        });

    private static IEnumerable<string> Targets(LibraryTargetSet set) => set.Items.Select(a => $"{a.GroupId} {a.FilterId} {a.Description}");

    /// <summary>Asks the tenant whether the groups and filters exist, and takes over their current names. Read-only.</summary>
    public static async Task<IReadOnlyList<LibraryTargetSet>> CheckAsync(IReadOnlyList<LibraryTargetSet> sets, IntuneDirectory directory, CancellationToken ct)
    {
        var groups = await directory.FindGroupsAsync(sets.SelectMany(s => s.Items).Where(a => a.IsGroup).Select(a => a.GroupId).OfType<string>(), ct).ConfigureAwait(false);
        IReadOnlyList<AssignmentFilter> filters = sets.SelectMany(s => s.Items).Any(a => a.FilterId != null) ? await directory.ListWindowsFiltersAsync(ct).ConfigureAwait(false) : [];
        var now = DateTime.UtcNow;
        return sets.Select(set =>
        {
            var missing = new List<string>();
            var items = set.Items.Select(a => a.Clone()).ToArray();
            foreach (var item in items)
            {
                if (item is { IsGroup: true, GroupId: { } group })
                    if (groups[group] is { } name) item.GroupName = name;
                    else missing.Add(group);
                if (item.FilterId is { } id)
                    if (filters.FirstOrDefault(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } filter) item.FilterName = filter.DisplayName;
                    else missing.Add(id);
            }
            return set with { Items = items, CheckedUtc = now, Missing = missing.Count == 0 ? null : missing.Distinct().ToArray() };
        }).ToArray();
    }

    /// <summary>What Intune would refuse, or what cannot be meant.</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<AppAssignment> items)
    {
        foreach (var item in items)
            foreach (var problem in item.Validate()) yield return $"{item.Description}: {problem}";
        foreach (var twice in items.GroupBy(Identity).Where(g => g.Count() > 1))
            yield return $"{twice.First().TargetText} is in the list more than once.";
        if (items.Count > 0 && items.All(a => a.Exclude)) yield return "Only excluded groups: nobody would get the app.";
    }

    /// <summary>
    /// Why Test or Production cannot be used in this zone of the tenant, for all apps or only one. Empty = ready. Checks what is known here; a rollout
    /// asks the tenant again.
    /// </summary>
    public static IReadOnlyList<string> Blockers(LibrarySnapshot library, Guid packageId, Guid tenantId, Guid? zoneId, LibraryAudience audience, IReadOnlyList<PackageAppInfo> apps, string? appKey = null)
    {
        var problems = new List<string>();
        var mine = library.Targets.Where(t => t.PackageId == packageId && t.TenantId == tenantId).Select(t => (t.ZoneId, t.Audience)).Distinct().Where(t => t != (zoneId, audience)).ToArray();
        var any = false;
        foreach (var key in appKey is null ? apps.Select(a => a.Key) : [appKey])
        {
            if (Effective(library, packageId, tenantId, zoneId, audience, apps, key) is not { } set) continue;
            any |= set.Items.Any(a => !a.Exclude);
            problems.AddRange(Problems(set.Items));
            foreach (var id in set.Missing ?? [])
                problems.Add(set.Items.FirstOrDefault(a => a.GroupId == id) is { } gone ? $"This group is no longer in the tenant: {gone.GroupName ?? id}."
                    : $"This device filter is no longer in the tenant: {set.Items.FirstOrDefault(a => a.FilterId == id)?.FilterName ?? id}.");
            // The same people cannot follow two versions. Excluding a group in one of the two is fine.
            foreach (var (zone, other) in mine)
            {
                var elsewhere = (Effective(library, packageId, tenantId, zone, other, apps, key)?.Items ?? []).Where(a => !a.Exclude).Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
                problems.AddRange(set.Items.Where(a => !a.Exclude && elsewhere.Contains(Identity(a))).Select(a => zone == zoneId ? $"{a.TargetText} is in both Test and Production."
                    : $"{a.TargetText} is also in {other} of {library.Zones.FirstOrDefault(z => z.ZoneId == zone)?.Name ?? "another zone"}."));
            }
        }
        if (!any) problems.Insert(0, "No groups chosen.");
        return problems.Distinct().ToArray();
    }

    internal static string Identity(AppAssignment item) => item.IsGroup ? (item.GroupId ?? "").ToLowerInvariant() : item.Target.ToString();
    private static string Key(string? appKey) => (appKey ?? "").Trim().ToUpperInvariant();
}
