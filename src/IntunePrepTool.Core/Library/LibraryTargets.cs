using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Library;

public enum LibraryAudience { Test, Production }

/// <summary>Assignments of one package in one tenant for Test or Production.</summary>
/// <param name="AppKey">Null = for every app of the package. Otherwise only for that Win32 app, instead of the general ones.</param>
/// <param name="CheckedUtc">When the tenant last confirmed the groups and filters.</param>
/// <param name="Missing">IDs of groups and filters that the tenant did not have at that moment.</param>
public sealed record LibraryTargetSet(Guid PackageId, Guid TenantId, LibraryAudience Audience, string? AppKey, AppAssignment[] Items,
    DateTime? CheckedUtc = null, string[]? Missing = null);

/// <param name="OwnVariant">Name of the variant that the organization of this tenant uses instead of the shared package.</param>
public sealed record PackageTenant(LibraryTenant Tenant, string? OwnVariant);

/// <summary>Which groups get a package, per tenant and for Test and Production. Only the plan: nothing here writes to Intune.</summary>
public static class LibraryTargets
{
    /// <summary>
    /// Tenants that can get this package, in the order of the zones. A package of one organization is only for its own tenants. A tenant
    /// whose organization has its own variant never gets the shared package by itself, so it is listed with that variant.
    /// </summary>
    public static IReadOnlyList<PackageTenant> Tenants(LibrarySnapshot library, Guid packageId)
    {
        if (!library.Summaries.TryGetValue(packageId, out var entry)) return [];
        var variants = library.Variants.Where(v => v.Value == packageId).Select(v => library.Summaries.GetValueOrDefault(v.Key)).OfType<LibraryEntry>().ToArray();
        var order = library.Zones.Select((z, i) => (z.ZoneId, i)).ToDictionary(z => z.ZoneId, z => z.i);
        return library.Tenants
            .Where(t => entry.Organization == null || LibraryStore.Same(entry.Organization, t.Organization))
            .Select(t => new PackageTenant(t, entry.Organization != null || t.Organization == null ? null : variants.FirstOrDefault(v => LibraryStore.Same(v.Organization, t.Organization))?.Name))
            .OrderBy(t => t.Tenant.ZoneId is { } zone ? order[zone] : int.MaxValue).ThenBy(t => t.Tenant.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary>What an app really gets: its own set, otherwise the one for all apps. Null = nothing was chosen.</summary>
    public static LibraryTargetSet? Effective(LibrarySnapshot library, Guid packageId, Guid tenantId, LibraryAudience audience, string? appKey) =>
        Find(library, packageId, tenantId, audience, appKey) ?? Find(library, packageId, tenantId, audience, null);

    /// <summary>Exactly the set of this app, or with null the one for all apps.</summary>
    public static LibraryTargetSet? Find(LibrarySnapshot library, Guid packageId, Guid tenantId, LibraryAudience audience, string? appKey) =>
        library.Targets.FirstOrDefault(t => t.PackageId == packageId && t.TenantId == tenantId && t.Audience == audience && Key(t.AppKey) == Key(appKey));

    /// <summary>Saves a set. An app with an empty set gets no assignment of its own. An empty set for all apps is removed.</summary>
    public static LibrarySnapshot Set(LibraryLocation library, LibraryTargetSet set, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        if (Tenants(draft.Current, set.PackageId).FirstOrDefault(t => t.Tenant.TenantId == set.TenantId) is not { } tenant)
            throw new LibraryStorageException(LibraryError.InvalidData, "This package is not available for this tenant. Refresh and try again.");
        if (tenant.OwnVariant is { } variant)
            throw new LibraryStorageException(LibraryError.InvalidData, $"{tenant.Tenant.Organization} has its own variant, {variant}. Choose the groups there.");
        if (Problems(set.Items).FirstOrDefault() is { } problem) throw new LibraryStorageException(LibraryError.InvalidData, problem);
        var value = set with { AppKey = string.IsNullOrWhiteSpace(set.AppKey) ? null : set.AppKey.Trim(), Items = set.Items.Select(a => a.Clone()).ToArray() };
        var index = draft.Targets.FindIndex(t => t.PackageId == set.PackageId && t.TenantId == set.TenantId && t.Audience == set.Audience && Key(t.AppKey) == Key(set.AppKey));
        if (value is { AppKey: null, Items.Length: 0 })
        {
            if (index >= 0) draft.Targets.RemoveAt(index);
        }
        else if (index >= 0) draft.Targets[index] = value;
        else draft.Targets.Add(value);
    });

    /// <summary>The app follows the set for all apps again.</summary>
    public static LibrarySnapshot Follow(LibraryLocation library, Guid packageId, Guid tenantId, LibraryAudience audience, string appKey, LibraryWriter? writer = null) =>
        LibraryStore.Change(library, writer, draft => draft.Targets.RemoveAll(t => t.PackageId == packageId && t.TenantId == tenantId && t.Audience == audience &&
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
                var index = draft.Targets.FindIndex(t => (t.PackageId, t.TenantId, t.Audience, Key(t.AppKey)) == (before[i].PackageId, before[i].TenantId, before[i].Audience, Key(before[i].AppKey)));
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
    /// Why Test or Production cannot be used in this tenant, for the given apps. Empty = ready. Checks what is known here; a rollout
    /// asks the tenant again.
    /// </summary>
    public static IReadOnlyList<string> Blockers(LibrarySnapshot library, Guid packageId, Guid tenantId, LibraryAudience audience, IReadOnlyList<string> appKeys)
    {
        var problems = new List<string>();
        var other = audience == LibraryAudience.Test ? LibraryAudience.Production : LibraryAudience.Test;
        var any = false;
        foreach (var key in appKeys)
        {
            if (Effective(library, packageId, tenantId, audience, key) is not { } set) continue;
            any |= set.Items.Any(a => !a.Exclude);
            problems.AddRange(Problems(set.Items));
            foreach (var id in set.Missing ?? [])
                problems.Add(set.Items.FirstOrDefault(a => a.GroupId == id) is { } gone ? $"This group is no longer in the tenant: {gone.GroupName ?? id}."
                    : $"This device filter is no longer in the tenant: {set.Items.FirstOrDefault(a => a.FilterId == id)?.FilterName ?? id}.");
            // The same people cannot belong to both. Excluding a group in one of the two is fine.
            var elsewhere = (Effective(library, packageId, tenantId, other, key)?.Items ?? []).Where(a => !a.Exclude).Select(Identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            problems.AddRange(set.Items.Where(a => !a.Exclude && elsewhere.Contains(Identity(a))).Select(a => $"{a.TargetText} is in both Test and Production."));
        }
        if (!any) problems.Insert(0, "No groups chosen.");
        return problems.Distinct().ToArray();
    }

    internal static string Identity(AppAssignment item) => item.IsGroup ? (item.GroupId ?? "").ToLowerInvariant() : item.Target.ToString();
    private static string Key(string? appKey) => (appKey ?? "").Trim().ToUpperInvariant();
}
