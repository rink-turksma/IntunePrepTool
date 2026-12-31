using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Library;

public enum RolloutState
{
    /// <summary>Busy, or it was interrupted.</summary>
    Started,

    /// <summary>Read back: Intune has everything of the plan.</summary>
    Done,

    /// <summary>Read back: Intune is as it was.</summary>
    NothingChanged,

    /// <summary>Only a part was done, or that could not be determined.</summary>
    Incomplete
}

/// <summary>One file per rollout in the folder "operations", written before the first change in Intune.</summary>
public sealed record LibraryOperation(int SchemaVersion, Guid LibraryId, Guid OperationId, Guid PackageId, Guid VersionId, Guid TenantId, LibraryAudience Audience,
    string User, string Computer, DateTime StartedUtc, DateTime? EndedUtc, RolloutState State, string[] Steps, string[] Results)
{
    public Guid? ZoneId { get; init; }

    /// <summary>The names at that moment, so the record can still be read when the version, tenant or zone is gone. Null in records of Preview66 and older.</summary>
    public string? Version { get; init; }
    public string? Tenant { get; init; }
    public string? Zone { get; init; }
}

/// <param name="Results">What was done, in order.</param>
/// <param name="After">What is left to do, from a new reading. Null = the tenant could not be read again.</param>
public sealed record RolloutResult(RolloutState State, string Message, IReadOnlyList<string> Results, PromotionTenant? After);

/// <summary>Write access to one tenant.</summary>
/// <param name="Names">Names of this tenant, in the library and on this PC.</param>
public sealed record RolloutTenant(IntuneDirectory Directory, IntuneUploader Uploader, IReadOnlyList<AssignmentFilter> Filters, IReadOnlyList<string> MissingPermissions,
    IReadOnlyCollection<string> Names, string? PrivacyUrl = null);

/// <summary>
/// The .intunewin files of exactly one version in the library, for any number of tenants. Those that were added with the version, or
/// else new ones made from its files. In a temporary folder that disappears afterwards. The library does not change.
/// </summary>
/// <param name="builder">Null: the Win32 Content Prep Tool is not installed.</param>
public sealed class LibraryBuild(LibrarySnapshot library, Guid versionId, ICustomerRepository customers, IIntuneWinBuilder? builder) : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "IntunePrepTool-rollout-" + Guid.NewGuid().ToString("N"));
    private PackageProject? _project;
    private readonly Dictionary<string, (string IntuneWin, string Detection)> _stored = new(StringComparer.OrdinalIgnoreCase);

    public Guid VersionId => versionId;

    public async Task<(PackageProject Project, IReadOnlyList<AppUpload> Uploads)> ForAsync(IReadOnlyCollection<string> appKeys, IProgress<string>? progress, CancellationToken ct)
    {
        if (await StoredAsync(appKeys, progress, ct).ConfigureAwait(false) is { } stored) return stored;
        if (builder is null) throw new InvalidOperationException("The Win32 Content Prep Tool is not installed. Install it on the Prerequisites page.");
        progress?.Report("Checking the files of this version in the library…");
        var project = _project ??= await Task.Run(() => LibraryPackages.Read(library, versionId, verify: true, ct), ct).ConfigureAwait(false);
        var apps = project.GetWin32Apps().Where(a => appKeys.Contains(a.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (project.CustomerName is { Length: > 0 } name && customers.Find(name) is null)
            progress?.Report($"{name} is not on this PC, so the scripts use the log folders of {Customer.AllName}.");
        var generator = PackageBuild.Generator(project, customers);
        foreach (var app in apps.Where(a => project.FindApp(a.Target)!.LastIntuneWin is null))
        {
            PackageBuild.Validate(project, app, installTest: false);
            progress?.Report($"Creating the .intunewin of {app.DisplayName}…");
            PackageBuild.Record(project, [await PackageBuild.BuildAsync(project, app, _folder, generator, builder, progress, ct).ConfigureAwait(false)]);
        }
        var uploads = await Task.Run(() => IntuneUploader.Plan(project, apps.Select(a => a.Target), cancellationToken: ct), ct).ConfigureAwait(false);
        return (project, [.. uploads.Select(u => u with { Origin = LibraryRollout.Origin(project.LibraryPackageId!.Value, versionId, u.App.Key) })]);
    }

    private async Task<(PackageProject, IReadOnlyList<AppUpload>)?> StoredAsync(IReadOnlyCollection<string> appKeys, IProgress<string>? progress, CancellationToken ct)
    {
        var needed = appKeys.Where(k => !_stored.ContainsKey(k)).ToArray();
        if (needed.Length > 0)
        {
            progress?.Report("Getting the .intunewin from the library…");
            if (await Task.Run(() => LibraryPackages.TakeBuilds(library, versionId, needed, _folder, ct), ct).ConfigureAwait(false) is not { } taken)
            {
                progress?.Report("This version was added without a .intunewin.");
                return null;
            }
            foreach (var (key, files) in taken) _stored[key] = files;
        }
        // Checked in full: the name, the commands and the logo in Intune come from the package file.
        var project = _project ??= await Task.Run(() => LibraryPackages.Read(library, versionId, verify: true, ct), ct).ConfigureAwait(false);
        return (project, [.. project.GetWin32Apps().Where(a => _stored.ContainsKey(a.Key) && appKeys.Contains(a.Key, StringComparer.OrdinalIgnoreCase))
            .Select(a => new AppUpload(a, _stored[a.Key].IntuneWin, _stored[a.Key].Detection, []) { Origin = LibraryRollout.Origin(project.LibraryPackageId!.Value, versionId, a.Key) })]);
    }

    public void Dispose() => SourceCopy.RemoveStaging(_folder);
}

/// <summary>
/// Carries out what <see cref="LibraryPromotion"/> proposed, for one tenant at a time and only after the user confirmed that tenant.
/// The old version loses its groups last, when the new one is confirmed. An uncertain outcome is never tried again: the tenant is read,
/// and a next proposal only has what is left.
/// </summary>
public static class LibraryRollout
{
    public const string OperationsFolder = "operations";

    /// <summary>Goes into the notes of an app in Intune, so that it can be found when its ID was not saved.</summary>
    internal static string Origin(Guid packageId, Guid versionId, string appKey) => $"IntunePrepTool library: {packageId:D} {versionId:D} {appKey}";

    /// <summary>A step was refused or not confirmed. No later step may follow.</summary>
    private sealed class StoppedException(string message) : Exception(message);

    private sealed class Direct<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    /// <param name="shown">The proposal that the user confirmed.</param>
    /// <param name="connect">Called after the build, so that signing in is recent.</param>
    /// <exception cref="Exception">Anything that is thrown happened before the first change in Intune.</exception>
    public static async Task<RolloutResult> RunAsync(LibraryLocation location, LibraryWriter? writer, PromotionPlan shown, Guid tenantId, LibraryBuild build,
        Func<CancellationToken, Task<RolloutTenant>> connect, IProgress<string>? progress, CancellationToken ct)
    {
        var before = shown.Tenants.Single(t => t.Tenant.TenantId == tenantId);
        if (before.State != PromotionState.Ready) throw new InvalidOperationException($"There is nothing to roll out in {before.Tenant.Name}.");
        if (build.VersionId != shown.Version.VersionId) throw new ArgumentException("This build is of another version.", nameof(build));
        await Task.Run(() => LibraryStore.Verify(location, writer), ct).ConfigureAwait(false);
        writer?.Doing($"rolling out {shown.Package.Name} {shown.Version.Version} in {before.Tenant.Name}");
        try
        {
            // First what takes long, so there is as little as possible between the last look and the first change.
            var keys = before.Steps.Where(s => s.Kind == PromotionStepKind.Publish).Select(s => s.AppKey).ToArray();
            var content = keys.Length == 0 ? default : await build.ForAsync(keys, progress, ct).ConfigureAwait(false);
            progress?.Report($"Reading {before.Tenant.Name} again…");
            var tenant = await connect(ct).ConfigureAwait(false);

            async Task<(PromotionTenant? Plan, PromotionReading Reading)> LookAsync(CancellationToken token)
            {
                var library = LibraryStore.Open(location.Folder, location.LibraryId, location.Mode);
                var apps = LibraryPackages.AppList(library, shown.Version.VersionId);
                var reading = await LibraryPromotion.ReadAsync(library, shown.Package.PackageId, tenantId, tenant.Names, tenant.Directory, tenant.Filters, tenant.MissingPermissions, token).ConfigureAwait(false);
                return (LibraryPromotion.Plan(library, shown.Version.VersionId, shown.Zone.ZoneId, shown.Audience, apps, [reading], shown.Replace)
                    .Tenants.FirstOrDefault(t => t.Tenant.TenantId == tenantId), reading);
            }
            var (now, read) = await LookAsync(ct).ConfigureAwait(false);
            if (now is null || LibraryPromotion.Fingerprint(now) != LibraryPromotion.Fingerprint(before))
                return new(RolloutState.NothingChanged, "Nothing was changed. Intune or the library is different from what you saw. Look at the new proposal first.", [], now);

            var operation = new LibraryOperation(LibraryStore.CurrentSchema, location.LibraryId, Guid.NewGuid(), shown.Package.PackageId, shown.Version.VersionId, tenantId, shown.Audience,
                Environment.UserName, Environment.MachineName, DateTime.UtcNow, null, RolloutState.Started, [.. now.Steps.Select(s => s.Text)], [])
                { ZoneId = shown.Zone.ZoneId, Version = shown.Version.Version, Tenant = before.Tenant.Name, Zone = shown.Zone.Name };
            var file = $"{operation.StartedUtc:yyyyMMdd-HHmmss-fff}-{operation.OperationId:N}-{operation.PackageId:N}.json";
            await Task.Run(() => LibraryStore.Record(location, writer, OperationsFolder, file, operation), ct).ConfigureAwait(false);

            var results = new List<string>();
            string? problem = null;
            var refused = false;
            void Did(string line)
            {
                results.Add(line);
                progress?.Report(line);
            }
            try { await ApplyAsync(location, writer, shown, now, read, content.Project, content.Uploads ?? [], tenant, Did, progress, ct).ConfigureAwait(false); }
            catch (StoppedException ex) { (problem, refused) = (ex.Message, true); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { (problem, refused) = ("Cancelled.", true); }
            catch (Exception ex) when (ex is GraphException or HttpRequestException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException
                                           or PartialUploadException or UnauthorizedAccessException or System.Text.Json.JsonException) { problem = ex.Message; }

            // What was sent is no proof, and neither is an error. Only what Intune returns now counts.
            progress?.Report("Reading the result…");
            PromotionTenant? after = null;
            try
            {
                PromotionReading reading;
                (after, reading) = await LookAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.Run(() => LibraryStatus.Save(location, reading.Apps, writer), CancellationToken.None).ConfigureAwait(false);
            }
            catch (LibraryStorageException ex) { Did($"The library could not be updated: {ex.Message}"); }
            catch (Exception ex) when (ex is GraphException or HttpRequestException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException)
            {
                Did($"The result could not be read: {ex.Message}");
            }
            var state = after switch
            {
                { State: PromotionState.UpToDate } when !refused => RolloutState.Done,
                not null when LibraryPromotion.Fingerprint(after) == LibraryPromotion.Fingerprint(before) => RolloutState.NothingChanged,
                _ => RolloutState.Incomplete
            };
            if (problem != null) Did(problem);
            var name = $"{shown.Package.Name} {shown.Version.Version}";
            var message = state switch
            {
                RolloutState.Done => $"{name} is assigned to {shown.Audience} in {before.Tenant.Name}, and Intune confirmed it.",
                RolloutState.NothingChanged => $"Nothing was changed in {before.Tenant.Name}. {problem}".TrimEnd(),
                _ => $"The rollout in {before.Tenant.Name} is not complete. {problem} {(after is null ? "Review again before you continue." : "The proposal shows what is left.")}".Replace("  ", " ")
            };
            try { await Task.Run(() => LibraryStore.Record(location, writer, OperationsFolder, file, operation with { EndedUtc = DateTime.UtcNow, State = state, Results = [.. results] }), CancellationToken.None).ConfigureAwait(false); }
            catch (LibraryStorageException ex) { Did($"The outcome could not be saved in the library: {ex.Message}"); }
            return new(state, message, results, after);
        }
        finally { writer?.Doing(null); }
    }

    private static async Task ApplyAsync(LibraryLocation location, LibraryWriter? writer, PromotionPlan plan, PromotionTenant tenant, PromotionReading reading,
        PackageProject? project, IReadOnlyList<AppUpload> uploads, RolloutTenant intune, Action<string> did, IProgress<string>? progress, CancellationToken ct)
    {
        var name = tenant.Tenant.Name;
        var published = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Someone else may have taken over while this was busy. Then nothing more happens from here.
        void MayContinue()
        {
            ct.ThrowIfCancellationRequested();
            try { LibraryStore.Verify(location, writer); }
            catch (LibraryStorageException ex) { throw new StoppedException(ex.Message); }
        }

        var superseding = tenant.Steps.Where(s => s.Kind == PromotionStepKind.Supersede).ToLookup(s => s.AppKey, StringComparer.OrdinalIgnoreCase);
        Supersedence[] Older(string key) => [.. superseding[key].Select(s => new Supersedence(s.AppId!, $"{s.AppName} {s.Version}", s.Replace))];
        void Superseded(string key)
        {
            foreach (var step in superseding[key]) did($"Superseded {step.AppName} {step.Version} ({(step.Replace ? "uninstall first" : "install over it")}).");
        }

        if (uploads.Count > 0)
        {
            uploads = [.. uploads.Select(u => u with { Supersedes = Older(u.App.Key) })];
            // Apps of this version that are there already, for the dependencies of the new ones.
            var existing = new Dictionary<AppTarget, string>();
            foreach (var app in reading.Apps.Where(a => a.Found && LibraryStore.Same(a.Version, plan.Version.Version)))
                if (AppTarget.TryParse(app.AppKey, out var target)) existing.TryAdd(target, app.AppId);
            var made = await intune.Uploader.UploadAsync(project!, uploads, intune.PrivacyUrl, existing, progress, ct, new Direct<UploadedApp>(app =>
            {
                published[app.Target.Key] = app.AppId;
                did($"New app in {name}: {app.DisplayName} {plan.Version.Version} ({app.AppId}).");
                // At once: whatever happens next, this app is never uploaded twice.
                try { LibraryStatus.Save(location, [new(plan.Package.PackageId, tenant.Tenant.TenantId, app.Target.Key, app.AppId, app.DisplayName, plan.Version.Version, true, [], DateTime.UtcNow)], writer); }
                catch (LibraryStorageException ex) { did($"Its app ID could not be saved in the library: {ex.Message}"); }
            })).ConfigureAwait(false);
            if (made.FirstOrDefault(m => m.Relationships is { Success: false }) is { } broken)
                throw new StoppedException($"The dependencies or supersedence of {broken.DisplayName} are not complete: {broken.Relationships!.Error}");
            foreach (var app in uploads) Superseded(app.App.Key);
        }

        // An app of this version that was in Intune already.
        foreach (var key in superseding.Select(g => g.Key).Where(k => !published.ContainsKey(k)))
        {
            var app = reading.Apps.First(a => a.Found && a.AppKey.Equals(key, StringComparison.OrdinalIgnoreCase) && LibraryStore.Same(a.Version, plan.Version.Version));
            await Task.Run(MayContinue, CancellationToken.None).ConfigureAwait(false);
            var set = await intune.Uploader.AddSupersedenceAsync(app.AppId, Older(key), progress, CancellationToken.None).ConfigureAwait(false);
            if (!set.Success) throw new StoppedException($"The supersedence of {app.Name} {app.Version} is not complete: {set.Error}");
            Superseded(key);
        }

        async Task SaveAsync(PromotionStep step, string appId, IReadOnlyList<AppAssignment> loaded, IReadOnlyList<AppAssignment> wanted)
        {
            await Task.Run(MayContinue, CancellationToken.None).ConfigureAwait(false);
            progress?.Report($"{step.AppName} {step.Version}:");
            // Not cancelled halfway: then nobody would know whether Intune took over the list.
            var saved = await intune.Directory.SaveAssignmentsAsync(appId, loaded, wanted, progress, CancellationToken.None).ConfigureAwait(false);
            if (!saved.Success) throw new StoppedException($"{step.AppName} {step.Version}: {saved.Error}");
        }
        AppAssignment[] Now(string appId) => reading.Apps.FirstOrDefault(a => a.AppId.Equals(appId, StringComparison.OrdinalIgnoreCase))?.Assignments!.Where(a => !a.FromPolicySet).ToArray() ?? [];

        foreach (var app in tenant.Steps.Where(s => s.Kind is PromotionStepKind.Add or PromotionStepKind.Change).GroupBy(s => s.AppKey, StringComparer.OrdinalIgnoreCase))
        {
            var id = app.First().AppId ?? published[app.Key];
            var loaded = Now(id);
            var changes = app.Where(s => s.Kind == PromotionStepKind.Change).ToArray();
            // A changed assignment keeps the settings in Intune that this app does not know.
            var wanted = loaded.Select(a => changes.FirstOrDefault(s => ReferenceEquals(s.Before, a)) is { } change ? Changed(change) : a)
                .Concat(app.Where(s => s.Kind == PromotionStepKind.Add).Select(s => s.Assignment!)).ToArray();
            await SaveAsync(app.First(), id, loaded, wanted).ConfigureAwait(false);
            foreach (var step in app) did($"{(step.Kind == PromotionStepKind.Add ? "Assigned" : "Changed")} {step.AppName} {step.Version}: {step.Assignment!.Description}.");
        }
        foreach (var app in tenant.Steps.Where(s => s.Kind == PromotionStepKind.Remove).GroupBy(s => s.AppId!, StringComparer.OrdinalIgnoreCase))
        {
            var loaded = Now(app.Key);
            await SaveAsync(app.First(), app.Key, loaded, loaded.Where(a => !app.Any(s => ReferenceEquals(s.Before, a))).ToArray()).ConfigureAwait(false);
            foreach (var step in app) did($"Removed from {step.AppName} {step.Version}: {step.Before!.Description}.");
        }
    }

    private static AppAssignment Changed(PromotionStep step)
    {
        var item = step.Assignment!.Clone();
        (item.Source, item.Edited) = (step.Before!.Source, true);
        return item;
    }

    /// <summary>What was recorded, oldest first. Unreadable files are skipped.</summary>
    /// <param name="packageId">Only of this package.</param>
    /// <param name="newest">Stops after this number, counted from the newest one.</param>
    public static IReadOnlyList<LibraryOperation> Operations(LibraryLocation library, Guid? packageId = null, int newest = int.MaxValue, CancellationToken token = default) => LibraryStore.Access<IReadOnlyList<LibraryOperation>>(() =>
    {
        var folder = Path.Combine(LibraryStore.Root(library.Folder, library.Mode), OperationsFolder);
        var found = new List<LibraryOperation>();
        if (!Directory.Exists(folder)) return found;
        // The names start with the time.
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").Select(f => Path.GetFileName(f)!).OrderDescending(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (found.Count >= newest) break;
            // Since Preview68 the name also has the package, so the files of all other packages stay closed.
            if (packageId is { } wanted && file.Split('-') is [_, _, _, _, var named] && !named.StartsWith(wanted.ToString("N"), StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var operation = LibraryStore.Read<LibraryOperation>(folder, file, LibraryError.InvalidData);
                if (packageId is null || operation.PackageId == packageId) found.Add(operation);
            }
            catch (LibraryStorageException) { }
        }
        return [.. found.OrderBy(o => o.StartedUtc)];
    });
}
