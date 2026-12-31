using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Library;

/// <summary>One app in Intune that belongs to a package, as it was read at <paramref name="ReadUtc"/>.</summary>
/// <param name="Version">The version that Intune shows. Null when it has none, or when the app was not found.</param>
/// <param name="Found">False: the app was no longer in Intune.</param>
/// <param name="Assignments">Null: they could not be read completely.</param>
public sealed record LibraryTenantApp(Guid PackageId, Guid TenantId, string AppKey, string AppId, string? Name, string? Version, bool Found,
    AppAssignment[]? Assignments, DateTime ReadUtc);

public enum VersionEvidence
{
    /// <summary>No groups were chosen, so there is nothing to compare.</summary>
    NoTargets,

    /// <summary>Intune installs it for another app of the package, which has the groups.</summary>
    Dependency,

    /// <summary>Not read, not linked, or not read completely.</summary>
    Unknown,
    NotAssigned,

    /// <summary>One version, but not for every chosen group.</summary>
    Partial,

    /// <summary>More than one version for the chosen groups.</summary>
    Mixed,

    /// <summary>One version for every chosen group.</summary>
    Assigned
}

/// <param name="Detail">What is behind it, for the user.</param>
public sealed record AssignedVersion(VersionEvidence Evidence, string? Version, string Detail)
{
    public string Text => Evidence switch
    {
        VersionEvidence.NoTargets => "—",
        VersionEvidence.Dependency => "Dependency",
        VersionEvidence.NotAssigned => "Not assigned",
        VersionEvidence.Assigned => Version ?? "No version",
        VersionEvidence.Partial => $"{Version ?? "No version"} (partly)",
        VersionEvidence.Mixed => $"Mixed: {Version}",
        _ => "Unknown"
    };
}

/// <summary>One line of the overview: an app of a package in one zone of a tenant.</summary>
/// <param name="InIntune">Versions of the apps that were found in Intune.</param>
/// <param name="ReadUtc">The oldest reading behind this line. Null = never read.</param>
public sealed record StatusLine(PackageTenant Tenant, string AppKey, string AppName, string LibraryVersion, string InIntune, AssignedVersion Test, AssignedVersion Production, DateTime? ReadUtc);

/// <summary>
/// Which version is assigned where. Only what Intune returned counts: an upload or a plan is no proof. Which versions devices really have
/// is another question that these readings do not answer.
/// </summary>
public static class LibraryStatus
{
    /// <summary>Apps that belong to the package in this tenant: read before, or in the package files of its versions.</summary>
    /// <param name="tenantNames">Names of this tenant, in the library and on this PC. Package files know a tenant only by name.</param>
    public static IReadOnlyList<(string AppKey, string AppId)> Known(LibrarySnapshot library, Guid packageId, Guid tenantId, IReadOnlyCollection<string> tenantNames)
    {
        var known = library.Apps.Where(a => a.PackageId == packageId && a.TenantId == tenantId).Select(a => (a.AppKey, a.AppId)).ToList();
        foreach (var version in LibraryVersion.NewestFirst(library.Versions.Where(v => v.PackageId == packageId)))
            foreach (var app in LibraryPackages.Apps(library, version.VersionId, tenantNames))
                known.AddRange(app.IntuneIds.Select(id => (app.AppKey, id)));
        // An app of another package in this library stays with that package.
        return known.DistinctBy(k => k.Item2, StringComparer.OrdinalIgnoreCase)
            .Where(k => !library.Apps.Any(a => a.TenantId == tenantId && a.PackageId != packageId && a.AppId.Equals(k.Item2, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    /// <summary>
    /// Apps in Intune that only the package file of this version knows. They have to stay known when the version is removed: otherwise a
    /// next rollout does not see that the old app still has the groups.
    /// </summary>
    internal static IReadOnlyList<LibraryTenantApp> OnlyIn(LibrarySnapshot library, Guid packageId, Guid versionId)
    {
        var result = new List<LibraryTenantApp>();
        foreach (var tenant in library.Tenants)
            try
            {
                foreach (var app in LibraryPackages.Apps(library, versionId, [tenant.Name]))
                    result.AddRange(app.IntuneIds.Select(id => new LibraryTenantApp(packageId, tenant.TenantId, app.AppKey, id, null, null, true, null, default)));
            }
            catch (Exception ex) when (ex is LibraryStorageException or InvalidDataException) { } // the file is damaged: that can be the reason to remove it
        return result.DistinctBy(a => (a.TenantId, a.AppId.ToUpperInvariant())).Where(a => !library.Apps.Any(known => Same(known, a))).ToArray();
    }

    /// <summary>Reads the apps and their assignments. Read-only.</summary>
    public static async Task<IReadOnlyList<LibraryTenantApp>> ReadAsync(Guid packageId, Guid tenantId, IReadOnlyList<(string AppKey, string AppId)> apps,
        IntuneDirectory directory, IReadOnlyList<AssignmentFilter> filters, CancellationToken ct)
    {
        var result = new List<LibraryTenantApp>();
        foreach (var (key, id) in apps)
        {
            var app = await directory.FindAppAsync(id, ct).ConfigureAwait(false);
            AppAssignment[]? assignments = null;
            if (app is not null)
                try { assignments = [.. await directory.ReadAssignmentsAsync(id, filters, ct, policySets: true).ConfigureAwait(false)]; }
                catch (InvalidDataException) { } // incomplete: the overview says so
            result.Add(new(packageId, tenantId, key, id, app?.DisplayName, app?.Version, app is not null, app is null ? [] : assignments, DateTime.UtcNow));
        }
        return result;
    }

    /// <summary>The same library with these readings in it. Not saved.</summary>
    public static LibrarySnapshot With(LibrarySnapshot library, IReadOnlyList<LibraryTenantApp> readings) =>
        library with { Apps = [.. library.Apps.Where(a => !readings.Any(r => Same(a, r))), .. readings] };

    /// <summary>Saves readings for everyone who uses the library. An older reading never replaces a newer one.</summary>
    public static LibrarySnapshot Save(LibraryLocation library, IReadOnlyList<LibraryTenantApp> readings, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        foreach (var reading in readings.Where(r => draft.Tenants.Any(t => t.TenantId == r.TenantId)))
        {
            var index = draft.Apps.FindIndex(a => Same(a, reading));
            if (index < 0) draft.Apps.Add(reading);
            else if (draft.Apps[index].PackageId == reading.PackageId && draft.Apps[index].ReadUtc < reading.ReadUtc) draft.Apps[index] = reading;
        }
    });

    private static bool Same(LibraryTenantApp a, LibraryTenantApp b) => a.TenantId == b.TenantId && a.AppId.Equals(b.AppId, StringComparison.OrdinalIgnoreCase);

    /// <param name="apps">The Win32 apps of the newest version.</param>
    public static IReadOnlyList<StatusLine> Overview(LibrarySnapshot library, Guid packageId, IReadOnlyList<PackageAppInfo> apps)
    {
        var newest = LibraryVersion.NewestFirst(library.Versions.Where(v => v.PackageId == packageId)).FirstOrDefault()?.Version ?? "—";
        return LibraryTargets.Tenants(library, packageId).Where(t => t.OwnVariant is null).SelectMany(tenant => apps.Concat(library.Apps
            // Apps that the newest version does not have any more, as long as somebody still gets them.
            .Where(a => a.PackageId == packageId && a.TenantId == tenant.Tenant.TenantId && a.Found && a.Assignments is { Length: > 0 } && !apps.Any(n => n.Key.Equals(a.AppKey, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(a => a.AppKey, StringComparer.OrdinalIgnoreCase).Select(a => new PackageAppInfo(a.AppKey, $"{a.Name ?? a.AppKey} (not in {newest})", []))).Select(app =>
        {
            var known = library.Apps.Where(a => a.PackageId == packageId && a.TenantId == tenant.Tenant.TenantId && a.AppKey.Equals(app.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var unread = known.Any(a => a.ReadUtc == default);
            var found = known.Where(a => a.Found).ToArray();
            var neededBy = LibraryTargets.NeededBy(apps, app.Key);
            AssignedVersion Of(LibraryAudience audience)
            {
                var set = LibraryTargets.Effective(library, packageId, tenant.Tenant.TenantId, tenant.ZoneId, audience, apps, app.Key);
                return set is null && neededBy.Count > 0 && library.Targets.Any(t => t.PackageId == packageId && t.TenantId == tenant.Tenant.TenantId && t.ZoneId == tenant.ZoneId && t.Audience == audience && t.Items.Length > 0)
                    ? new(VersionEvidence.Dependency, null, $"No assignment needed: Intune installs it for {string.Join(" and ", neededBy.Select(a => a.Name))}.") : Assigned(known, set);
            }
            return new StatusLine(tenant, app.Key, app.Name, newest, known.Length == 0 || unread ? "Unknown" : found.Length == 0 ? "Not found" : Versions(found), Of(LibraryAudience.Test), Of(LibraryAudience.Production),
                known.Length == 0 || unread ? null : known.Min(a => a.ReadUtc));
        })).ToArray();
    }

    private static string Versions(IEnumerable<LibraryTenantApp> apps) => string.Join(", ", apps.Select(a => a.Version ?? "no version").Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(v => Prerequisites.ToolVersion.TryParse(v)?.Value ?? new Version(0, 0, 0, 0)));

    /// <summary>Compares the chosen groups with what Intune returned for each app of this package.</summary>
    internal static AssignedVersion Assigned(IReadOnlyList<LibraryTenantApp> known, LibraryTargetSet? set)
    {
        var wanted = (set?.Items ?? []).Where(a => !a.Exclude).DistinctBy(LibraryTargets.Identity).ToArray();
        if (wanted.Length == 0) return new(VersionEvidence.NoTargets, null, "No groups chosen.");
        if (known.Count == 0) return new(VersionEvidence.Unknown, null, "No app in this tenant is linked to this package, or it was not read yet.");
        if (known.Where(a => a.Found).FirstOrDefault(a => a.Assignments is null) is { } unread)
            return new(VersionEvidence.Unknown, null, unread.ReadUtc == default ? "An app of a removed version was not read yet. Choose Read all tenants." : $"The assignments of {unread.Name} {unread.Version} could not be read completely.");

        var having = wanted.Select(target => (Target: target, Apps: known.Where(a => a.Found && a.Assignments!.Any(x =>
            !x.Exclude && x.Intent != AssignmentIntent.Uninstall && LibraryTargets.Identity(x) == LibraryTargets.Identity(target))).ToArray())).ToArray();
        var apps = having.SelectMany(h => h.Apps).DistinctBy(a => a.AppId).ToArray();
        if (apps.Length == 0) return new(VersionEvidence.NotAssigned, null, "None of the chosen groups has an app of this package.");
        var detail = string.Join("\n", having.Select(h => $"{h.Target.TargetText}: {(h.Apps.Length == 0 ? "not assigned" : Versions(h.Apps))}"));
        var versions = Versions(apps);
        if (apps.Select(a => a.Version?.ToUpperInvariant()).Distinct().Count() > 1) return new(VersionEvidence.Mixed, versions, detail);
        return new(having.Any(h => h.Apps.Length == 0) ? VersionEvidence.Partial : VersionEvidence.Assigned, apps[0].Version, detail);
    }
}
