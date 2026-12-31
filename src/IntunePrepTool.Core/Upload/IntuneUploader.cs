using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.Core.Upload;

/// <summary>A Win32 app that already exists in the tenant (for supersedence).</summary>
public sealed record TenantApp(string Id, string DisplayName, string? Version, string? Publisher)
{
    public override string ToString() => string.IsNullOrWhiteSpace(Version) ? DisplayName : $"{DisplayName} {Version}";
}

/// <summary>An existing app the new app supersedes. Replace = Intune uninstalls the old app first; otherwise it updates.</summary>
public sealed record Supersedence(string AppId, string DisplayName, bool Replace);

/// <summary>Session-only metadata for an existing external archive.</summary>
public sealed record ExternalInstaller(string File, string Detection, string Install, string Uninstall)
{
    public void Validate()
    {
        if (!System.IO.File.Exists(File) || !File.EndsWith(".intunewin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose an existing .intunewin file.");
        if (!System.IO.File.Exists(Detection) || !Detection.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(System.IO.File.ReadAllText(Detection)))
            throw new InvalidOperationException("Choose a non-empty PowerShell detection script.");
        if (string.IsNullOrWhiteSpace(Install) || string.IsNullOrWhiteSpace(Uninstall))
            throw new InvalidOperationException("Enter both install and uninstall commands.");
    }
}

/// <summary>One Win32 app to upload: the built .intunewin, its detection script and the apps it supersedes.</summary>
public sealed record AppUpload(Win32AppDefinition App, string IntuneWinPath, string DetectionScriptPath, IReadOnlyList<Supersedence> Supersedes)
{
    /// <summary>Assignments to set after the upload (from the package, for the chosen tenant).</summary>
    public IReadOnlyList<AppAssignment> Assignments { get; init; } = [];

    /// <summary>
    /// The app in Intune that gets this content instead of a new app. Its name, texts, logo, assignments and
    /// supersedence stay as they are in Intune.
    /// </summary>
    public string? UpdateAppId { get; init; }

    /// <summary>Extra line in the notes of a new app: where it came from.</summary>
    public string? Origin { get; init; }
}

/// <summary>Result per uploaded app.</summary>
/// <summary>Outcome of a step after the upload (relationships, assignments), checked by reading it back from Intune.</summary>
public sealed record StepResult(bool Success, IReadOnlyList<string> Lines, string? Error = null);

/// <summary>Result per uploaded app. <see cref="Relationships"/> is null when the app has no dependencies or supersedence.</summary>
public sealed record UploadedApp(AppTarget Target, string AppId, string DisplayName)
{
    public StepResult? Relationships { get; init; }

    /// <summary>Null when no assignments were configured for this tenant.</summary>
    public StepResult? Assignments { get; init; }

    /// <summary>An existing app was updated; no new app was created.</summary>
    public bool Updated { get; init; }
}

/// <summary>
/// Some apps are in Intune, a later one failed. The relationships and assignments of <see cref="Uploaded"/> have been set.
/// </summary>
public sealed class PartialUploadException(IReadOnlyList<UploadedApp> uploaded, IReadOnlyList<AppUpload> missing, Exception cause)
    : Exception(cause.Message, cause)
{
    public IReadOnlyList<UploadedApp> Uploaded { get; } = uploaded;

    /// <summary>The app that failed and the ones after it.</summary>
    public IReadOnlyList<AppUpload> Missing { get; } = missing;
}

/// <summary>
/// Uploads Win32 apps to Intune with Microsoft Graph (app-only token of the tenant's certificate):
/// create the win32LobApp, upload the encrypted content to Azure Storage in blocks, commit it with the
/// encryption info from Detection.xml, set the committed content version, and finally set dependencies
/// (in install order) and supersedence with updateRelationships.
/// </summary>
public sealed class IntuneUploader(HttpClient http, string accessToken)
{
    /// <summary>
    /// Block size. Small blocks spread a file over more parallel connections (a slow connection then holds up less),
    /// and a failed block costs little to send again.
    /// </summary>
    private const int MaxChunkSize = 2 * 1024 * 1024;
    private readonly GraphApi _graph = new(http, accessToken, GraphApi.BetaUrl);

    /// <summary>Poll interval while Intune prepares the storage URI or processes the commit (tests use 0).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Longest wait per Intune processing stage. The storage address is usually ready within seconds, but the
    /// Intune service queue can take minutes; the commit of a large file can take longer.
    /// </summary>
    public TimeSpan StageTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A block is aborted and retried when no bytes have been sent and no answer came for this long.
    /// A slow line keeps going as long as data flows; a blocked connection fails instead of waiting forever.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// After the last byte of a block is handed to the network, the data can still be in the OS send buffer
    /// (Windows grows it automatically). Azure answers when everything arrived, so the answer may take this long.
    /// </summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts per block.</summary>
    public int BlockAttempts { get; init; } = 5;

    /// <summary>The SAS address is valid for a limited time; renew it when the upload takes longer than this.</summary>
    public TimeSpan RenewAfter { get; init; } = TimeSpan.FromMinutes(7);

    /// <summary>Pause between two attempts while Azure Storage refuses the address with 403.</summary>
    public TimeSpan AddressPause { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a new address may be refused before a new one is requested (Azure documents about 30 seconds).</summary>
    public TimeSpan AddressPatience { get; init; } = TimeSpan.FromSeconds(75);

    /// <summary>The upload fails when an address is still refused after this time.</summary>
    public TimeSpan AddressGiveUp { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>detection.ps1 of the same build: &lt;build&gt;\&lt;app&gt;\output\install.intunewin → &lt;build&gt;\&lt;app&gt;\source\detection.ps1.</summary>
    public static string DetectionScriptFor(string intuneWin) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(intuneWin)!)!, "source", "detection.ps1");

    /// <summary>
    /// Upload list for the chosen apps in install order, from the last Create .intunewin.
    /// Throws when an app has not been built (or its files are gone).
    /// </summary>
    public static IReadOnlyList<AppUpload> Plan(PackageProject project, IEnumerable<AppTarget> targets,
        IReadOnlyDictionary<AppTarget, IReadOnlyList<Supersedence>>? supersedes = null, string? tenantName = null,
        ExternalInstaller? external = null, CancellationToken cancellationToken = default, IReadOnlyDictionary<AppTarget, string>? updates = null)
    {
        var chosen = targets.ToHashSet();
        var uploads = new List<AppUpload>();
        foreach (var app in project.GetWin32Apps().Where(a => chosen.Contains(a.Target)))
        {
            var entry = project.FindApp(app.Target);
            var file = entry?.LastIntuneWin;
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
                throw new InvalidOperationException($"{app.DisplayName} has no .intunewin yet. Use Create .intunewin first.");
            if (external != null)
            {
                if (chosen.Count != 1 || !string.Equals(file, external.File, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Select only the external app matching this archive.");
                external.Validate();
            }
            var detection = external?.Detection ?? DetectionScriptFor(file);
            if (!File.Exists(detection))
                throw new InvalidOperationException($"The detection script of {app.DisplayName} is missing ({detection}). Create the .intunewin again.");
            if (external == null && entry?.LastBuildFingerprint is { } saved)
            {
                var inputs = Building.BuildFingerprint.Inputs(project, app, cancellationToken);
                if (saved != Building.BuildFingerprint.Complete(inputs, file, detection, cancellationToken))
                    throw new InvalidOperationException($"{app.DisplayName} has changed since its last build. Use Create .intunewin again before uploading.");
            }
            var definition = external == null ? app : app with
            {
                ExternalInstallCommand = external.Install,
                ExternalUninstallCommand = external.Uninstall
            };
            if (updates is not null && updates.TryGetValue(app.Target, out var updateId))
            {
                uploads.Add(new AppUpload(definition, file, detection, []) { UpdateAppId = updateId });
                continue;
            }
            uploads.Add(new AppUpload(definition, file, detection,
                supersedes is not null && supersedes.TryGetValue(app.Target, out var list) ? list : [])
            {
                Assignments = tenantName is not null && entry!.Assignments.TryGetValue(tenantName, out var assignments)
                    ? assignments.Select(a => a.Clone()).ToList()
                    : []
            });
        }
        return uploads;
    }

    /// <summary>All Win32 apps in the tenant, sorted by name (for choosing supersedence).</summary>
    public async Task<IReadOnlyList<TenantApp>> ListWin32AppsAsync(CancellationToken ct)
    {
        var apps = new List<TenantApp>();
        // No $select: displayVersion only exists on the derived win32LobApp type, and $select on the
        // mobileApps collection is validated against the base type (400 "Could not find a property").
        string? next = "deviceAppManagement/mobileApps?$filter=isof('microsoft.graph.win32LobApp')";
        while (next is not null)
        {
            var page = await _graph.GetAsync(next, ct).ConfigureAwait(false);
            foreach (var app in page["value"]?.AsArray() ?? [])
            {
                if (app?["id"]?.GetValue<string>() is not { } id) continue;
                apps.Add(new TenantApp(id, app["displayName"]?.GetValue<string>() ?? id,
                    app["displayVersion"]?.GetValue<string>(), app["publisher"]?.GetValue<string>()));
            }
            next = page["@odata.nextLink"]?.GetValue<string>();
        }
        return apps.OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(a => a.Version).ToList();
    }

    /// <summary>Lets an app that is in Intune already supersede older ones. Its other relationships go along: the call replaces the whole list.</summary>
    public async Task<StepResult> AddSupersedenceAsync(string appId, IReadOnlyList<Supersedence> older, IProgress<string>? progress, CancellationToken ct)
    {
        try
        {
            var path = $"deviceAppManagement/mobileApps/{appId}/relationships";
            var current = await _graph.GetAsync(path, ct).ConfigureAwait(false);
            if (current["value"] is not JsonArray rows || current["@odata.nextLink"] is not null) return new(false, [], "The current relationships could not be read completely.");
            var kept = CopyRelationships(rows);
            var all = new JsonArray([.. kept.Where(k => !older.Any(o => o.AppId.Equals(k["targetId"]!.ToString(), StringComparison.OrdinalIgnoreCase))), .. older.Select(Relationship)]);
            await _graph.PostAsync($"deviceAppManagement/mobileApps/{appId}/updateRelationships", new JsonObject { ["relationships"] = all }, ct).ConfigureAwait(false);
            var present = ((await _graph.GetAsync(path, ct).ConfigureAwait(false))["value"]?.AsArray() ?? []).Select(r => r?["targetId"]?.ToString()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            string[] lines = [.. older.Select(o => $"{(present.Contains(o.AppId) ? "OK      " : "MISSING ")}Supersedes: {o.DisplayName} ({(o.Replace ? "replace" : "update")})")];
            foreach (var line in lines) progress?.Report(line);
            var complete = older.All(o => present.Contains(o.AppId)) && kept.All(k => present.Contains(k["targetId"]!.ToString()));
            return new(complete, lines, complete ? null : "Intune did not keep every relationship.");
        }
        catch (Exception ex) when (ex is GraphException or HttpRequestException or InvalidDataException) { return new(false, [], ex.Message); }
    }

    private static JsonObject Relationship(Supersedence old) => new()
    {
        ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence", ["targetId"] = old.AppId, ["supersedenceType"] = old.Replace ? "replace" : "update"
    };

    /// <summary>The relationships of the app itself, as they can be sent back. "parent" rows belong to the other app.</summary>
    private static List<JsonObject> CopyRelationships(JsonArray rows)
    {
        var result = new List<JsonObject>();
        foreach (var item in rows.OfType<JsonObject>())
        {
            if (item["targetType"]?.ToString() == "parent" || item["targetId"]?.ToString() is not { } targetId) continue;
            var copy = new JsonObject { ["@odata.type"] = item["@odata.type"]?.DeepClone(), ["targetId"] = targetId };
            foreach (var name in new[] { "dependencyType", "supersedenceType" })
                if (item[name] is { } value) copy[name] = value.DeepClone();
            result.Add(copy);
        }
        return result;
    }

    /// <param name="existingIds">App IDs of earlier uploads to this tenant, for dependencies on apps not uploaded now.</param>
    /// <param name="uploaded">Reports each app as soon as it is in Intune, so its ID is kept when a later step fails.</param>
    /// <exception cref="PartialUploadException">At least one app was uploaded before another one failed.</exception>
    public async Task<IReadOnlyList<UploadedApp>> UploadAsync(PackageProject project, IReadOnlyList<AppUpload> uploads, string? privacyUrl,
        IReadOnlyDictionary<AppTarget, string> existingIds, IProgress<string>? progress, CancellationToken ct, IProgress<UploadedApp>? uploaded = null)
    {
        Exception? failure = null;
        var results = new List<UploadedApp>();
        var ids = new Dictionary<AppTarget, string>(existingIds);
        foreach (var upload in uploads)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"── {upload.App.DisplayName} ({upload.App.Target.DisplayName(true)})");
            string id;
            try { id = await UploadAppAsync(project, upload, privacyUrl, progress, ct).ConfigureAwait(false); }
            catch (Exception ex) when (results.Count > 0 && !ct.IsCancellationRequested)
            {
                // Finish what is in Intune already. Without this the next attempt would create those apps again.
                failure = ex;
                progress?.Report($"ERROR: {upload.App.DisplayName} was not uploaded: {ex.Message}");
                progress?.Report("Completing the app(s) that were uploaded…");
                break;
            }
            ids[upload.App.Target] = id;
            results.Add(new UploadedApp(upload.App.Target, id, upload.App.DisplayName) { Updated = upload.UpdateAppId is not null });
            uploaded?.Report(results[^1]);
        }

        // Relationships last: every dependency target must exist first. updateRelationships replaces the
        // relationships of the app, so dependencies and supersedence go in one call. A failure here does not
        // undo the upload: the app is in Intune, only the relationship result is reported.
        for (var i = 0; i < results.Count; i++)
        {
            var upload = uploads[i];
            var appId = ids[upload.App.Target];
            var relationships = new JsonArray();
            var wanted = new List<(string TargetId, string Text)>();
            var skipped = new List<string>();
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (upload.UpdateAppId is not null && upload.App.DependsOn.Count > 0)
            {
                // The call below replaces all relationships of the app, so what is there goes along.
                try
                {
                    var current = await _graph.GetAsync($"deviceAppManagement/mobileApps/{appId}/relationships", ct).ConfigureAwait(false);
                    foreach (var copy in CopyRelationships(current["value"]?.AsArray() ?? []))
                    {
                        relationships.Add(copy);
                        kept.Add(copy["targetId"]!.ToString());
                    }
                }
                catch (Exception ex) when (ex is GraphException or HttpRequestException)
                {
                    progress?.Report($"The relationships of {upload.App.DisplayName} could not be read and stay as they are: {ex.Message}");
                    results[i] = results[i] with { Relationships = new StepResult(false, ["FAILED  Reading the current relationships"], ex.Message) };
                    continue;
                }
            }
            foreach (var dependency in upload.App.DependsOn)
            {
                if (ids.TryGetValue(dependency, out var dependencyId))
                {
                    if (kept.Contains(dependencyId)) continue;
                    relationships.Add(new JsonObject
                    {
                        ["@odata.type"] = "#microsoft.graph.mobileAppDependency",
                        ["targetId"] = dependencyId,
                        ["dependencyType"] = "autoInstall"
                    });
                    wanted.Add((dependencyId, $"Dependency: {project.AppName(dependency)} (auto install)"));
                }
                else
                {
                    skipped.Add($"Dependency on {dependency.DisplayName(true)} skipped: that app is not in this tenant yet. Upload it and then this app again.");
                }
            }
            foreach (var old in upload.Supersedes)
            {
                relationships.Add(Relationship(old));
                wanted.Add((old.AppId, $"Supersedes: {old.DisplayName} ({(old.Replace ? "replace" : "update")})"));
            }
            foreach (var line in skipped) progress?.Report(line);
            if (upload.UpdateAppId is not null && wanted.Count == 0)
            {
                if (kept.Count > 0) progress?.Report($"Relationships of {upload.App.DisplayName} stay as they are.");
                if (skipped.Count > 0) results[i] = results[i] with { Relationships = new StepResult(false, skipped, "Not all dependencies could be set.") };
                continue;
            }
            if (relationships.Count == 0)
            {
                if (skipped.Count > 0) results[i] = results[i] with { Relationships = new StepResult(false, skipped, "Not all dependencies could be set.") };
                continue;
            }

            progress?.Report($"Setting {relationships.Count} relationship(s) for {upload.App.DisplayName}…");
            try
            {
                await _graph.PostAsync($"deviceAppManagement/mobileApps/{appId}/updateRelationships",
                    new JsonObject { ["relationships"] = relationships }, ct).ConfigureAwait(false);
                // Read back: the call can succeed while Intune drops a relationship it does not accept.
                var actual = await _graph.GetAsync($"deviceAppManagement/mobileApps/{appId}/relationships", ct).ConfigureAwait(false);
                var present = (actual["value"]?.AsArray() ?? [])
                    .Select(r => r?["targetId"]?.GetValue<string>())
                    .Where(id => id is not null)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var lines = wanted.Select(w => (present.Contains(w.TargetId) ? "OK      " : "MISSING ") + w.Text).Concat(skipped).ToList();
                var ok = skipped.Count == 0 && wanted.All(w => present.Contains(w.TargetId));
                foreach (var line in lines) progress?.Report(line);
                progress?.Report(ok
                    ? $"Relationships of {upload.App.DisplayName} set and confirmed."
                    : $"Relationships of {upload.App.DisplayName} are not complete; check the app in Intune → Properties.");
                results[i] = results[i] with { Relationships = new StepResult(ok, lines, ok ? null : "Intune did not keep every relationship.") };
            }
            catch (Exception ex) when (ex is GraphException or HttpRequestException or InvalidDataException)
            {
                progress?.Report($"Setting the relationships of {upload.App.DisplayName} failed: {ex.Message}");
                results[i] = results[i] with
                {
                    Relationships = new StepResult(false, wanted.Select(w => "FAILED  " + w.Text).Concat(skipped).ToList(), ex.Message)
                };
            }
        }
        // Assignments last, once the app (and its relationships) exist.
        var directory = new IntuneDirectory(http, accessToken);
        for (var i = 0; i < results.Count; i++)
        {
            if (uploads[i].Assignments.Count == 0) continue;
            progress?.Report($"Assignments of {uploads[i].App.DisplayName}:");
            var result = await directory.AssignAsync(results[i].AppId, uploads[i].Assignments, progress, ct).ConfigureAwait(false);
            progress?.Report(result.Success
                ? $"Assignments of {uploads[i].App.DisplayName} set and confirmed."
                : $"Assignments of {uploads[i].App.DisplayName} are not complete: {result.Error}");
            results[i] = results[i] with { Assignments = result };
        }
        if (failure is not null) throw new PartialUploadException(results, uploads.Skip(results.Count).ToList(), failure);
        return results;
    }

    private async Task<string> UploadAppAsync(PackageProject project, AppUpload upload, string? privacyUrl, IProgress<string>? progress, CancellationToken ct)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        // Validate and extract before creating a remote object. A bad archive must not leave a draft.
        // Never on the caller's thread: a large archive on a share takes a while.
        var (package, detection, content) = await Task.Run(() =>
        {
            var file = Building.BlockingIo.Run(() => IntuneWinFile.Read(upload.IntuneWinPath), ct);
            var script = Building.BlockingIo.Run(() => File.ReadAllBytes(upload.DetectionScriptPath), ct);
            return (file, script, file.ExtractContent(progress, ct));
        }, ct).ConfigureAwait(false);
        try
        {
            return await PublishAsync(project, upload, privacyUrl, progress, package, detection, content, timer, ct).ConfigureAwait(false);
        }
        finally { File.Delete(content); }
    }

    private async Task<string> PublishAsync(PackageProject project, AppUpload upload, string? privacyUrl,
        IProgress<string>? progress, IntuneWinFile package, byte[] detection, string content,
        System.Diagnostics.Stopwatch timer, CancellationToken ct)
    {
        JsonObject? existing = null;
        string appId;
        if (upload.UpdateAppId is { } updateId)
        {
            appId = updateId;
            existing = await ReadForUpdateAsync(upload.App, appId, ct).ConfigureAwait(false);
            progress?.Report($"Updating the existing app {existing["displayName"]} {existing["displayVersion"]} (app ID {appId}). It keeps working with its current content until the new content is ready.");
        }
        else
        {
            progress?.Report("Creating the Win32 app…");
            var app = await _graph.PostAsync("deviceAppManagement/mobileApps", AppBody(project, upload.App, package, detection, privacyUrl, upload.Origin), ct).ConfigureAwait(false);
            appId = Value(app, "id");
        }
        var basePath = $"deviceAppManagement/mobileApps/{appId}/microsoft.graph.win32LobApp/contentVersions";
        if (existing is null) progress?.Report($"Created the Win32 app (app ID {appId}).");
        var completed = false;
        var switching = false;
        try
        {
            var version = await _graph.PostAsync(basePath, [], ct).ConfigureAwait(false);
            var versionId = Value(version, "id");
            var encryptedSize = new FileInfo(content).Length;
            var file = await _graph.PostAsync($"{basePath}/{versionId}/files", new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppContentFile",
                ["name"] = package.ContentFileName,
                ["size"] = package.UnencryptedSize,
                ["sizeEncrypted"] = encryptedSize,
                ["manifest"] = null,
                ["isDependency"] = false
            }, ct).ConfigureAwait(false);
            var filePath = $"{basePath}/{versionId}/files/{Value(file, "id")}";

            progress?.Report($"Content file registered ({encryptedSize / 1048576.0:N1} MB encrypted). Waiting for the Azure Storage upload address…");
            var ready = await WaitForStateAsync(filePath, "azureStorageUriRequest", progress, ct).ConfigureAwait(false);
            var storageUri = Value(ready, "azureStorageUri");
            var prepared = timer.Elapsed;
            progress?.Report("Azure Storage address received.");

            await UploadBlocksAsync(filePath, storageUri, content, encryptedSize, progress, ct).ConfigureAwait(false);

            var transferred = timer.Elapsed;
            progress?.Report("Committing the content…");
            var e = package.Encryption;
            await _graph.PostAsync($"{filePath}/commit", new JsonObject
            {
                ["fileEncryptionInfo"] = new JsonObject
                {
                    ["encryptionKey"] = e.EncryptionKey,
                    ["macKey"] = e.MacKey,
                    ["initializationVector"] = e.InitializationVector,
                    ["mac"] = e.Mac,
                    ["profileIdentifier"] = e.ProfileIdentifier,
                    ["fileDigest"] = e.FileDigest,
                    ["fileDigestAlgorithm"] = e.FileDigestAlgorithm
                }
            }, ct).ConfigureAwait(false);
            await WaitForStateAsync(filePath, "commitFile", progress, ct, CommitTimeout(encryptedSize)).ConfigureAwait(false);

            // One request, so an existing app never has new content with the old detection or the other way around.
            var change = existing is null ? new JsonObject { ["@odata.type"] = "#microsoft.graph.win32LobApp" }
                : UpdateBody(existing, AppBody(project, upload.App, package, detection, privacyUrl));
            change["committedContentVersion"] = versionId;
            switching = true;
            await _graph.PatchAsync($"deviceAppManagement/mobileApps/{appId}", change, ct).ConfigureAwait(false);
            completed = true;
            var elapsed = timer.Elapsed;
            progress?.Report($"{(existing is null ? "Uploaded" : "Updated")} {upload.App.DisplayName} (app ID {appId}).");
            progress?.Report($"Upload time: {elapsed.TotalSeconds:F2} s total · preparation {prepared.TotalSeconds:F2} s · Azure transfer {(transferred-prepared).TotalSeconds:F2} s · Intune commit {(elapsed-transferred).TotalSeconds:F2} s.");
            return appId;
        }
        finally
        {
            if (!completed && existing is not null)
                progress?.Report(switching ? $"It is not certain whether app {appId} was updated. Check its version in Intune → Apps → Windows."
                    : $"The existing app {appId} was not changed; it keeps its current content.");
            else if (!completed)
            {
                // Don't leave an app without content in the tenant: it shows as a broken app in Intune.
                try
                {
                    await _graph.DeleteAsync($"deviceAppManagement/mobileApps/{appId}", CancellationToken.None).ConfigureAwait(false);
                    progress?.Report($"Removed the incomplete app {appId} from Intune.");
                }
                catch (Exception ex) when (ex is GraphException or HttpRequestException or TaskCanceledException)
                {
                    progress?.Report($"The incomplete app {appId} could not be removed ({ex.Message}). Delete it in Intune → Apps → Windows.");
                }
            }
        }
    }

    /// <summary>Checks that this app can take the new content. Nothing changes yet.</summary>
    private async Task<JsonObject> ReadForUpdateAsync(Win32AppDefinition app, string appId, CancellationToken ct)
    {
        JsonObject existing;
        try { existing = await _graph.GetAsync($"deviceAppManagement/mobileApps/{appId}", ct).ConfigureAwait(false); }
        catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"{app.DisplayName} is no longer in this tenant. Load the apps again and upload it as a new app.", ex);
        }
        if (existing["@odata.type"]?.ToString() != "#microsoft.graph.win32LobApp")
            throw new InvalidOperationException($"{existing["displayName"]} is not a Win32 app and can't be updated.");
        // Intune does not change the install behavior of an app that exists.
        var account = app.Context == InstallContext.System ? "system" : "user";
        if (existing["installExperience"]?["runAsAccount"]?.ToString() is { } current && !string.Equals(current, account, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{existing["displayName"]} installs as {current} in Intune and this app as {account}. Upload it as a new app.");
        return existing;
    }

    /// <summary>
    /// Only what belongs to the content: version, commands, architecture, restart behavior and detection.
    /// Name, description, logo, notes, return codes and extra requirement rules may have been edited in Intune and stay.
    /// </summary>
    internal static JsonObject UpdateBody(JsonObject existing, JsonObject full)
    {
        var body = new JsonObject { ["@odata.type"] = "#microsoft.graph.win32LobApp" };
        foreach (var name in new[] { "displayVersion", "fileName", "setupFilePath", "installCommandLine", "uninstallCommandLine", "applicableArchitectures" })
            body[name] = full[name]?.DeepClone();
        var experience = existing["installExperience"]?.DeepClone() as JsonObject ?? full["installExperience"]!.DeepClone().AsObject();
        experience["deviceRestartBehavior"] = full["installExperience"]!["deviceRestartBehavior"]!.DeepClone();
        body["installExperience"] = experience;
        body["rules"] = new JsonArray([.. (existing["rules"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(rule => rule["ruleType"]?.ToString() != "detection").Concat(full["rules"]!.AsArray().OfType<JsonObject>()).Select(rule => (JsonNode)rule.DeepClone())]);
        return body;
    }

    internal static JsonObject AppBody(PackageProject project, Win32AppDefinition app, IntuneWinFile package, byte[] detection, string? privacyUrl, string? origin = null)
    {
        var body = new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.win32LobApp",
            ["displayName"] = app.DisplayName,
            ["description"] = string.IsNullOrWhiteSpace(app.CompanyPortalDescription) ? app.DisplayName : app.CompanyPortalDescription,
            ["publisher"] = string.IsNullOrWhiteSpace(project.Publisher) ? "Unknown" : project.Publisher,
            ["displayVersion"] = app.Version,
            ["isFeatured"] = false,
            ["notes"] = "Created with IntunePrepTool 2.0" + (origin is null ? "" : "\n" + origin),
            ["fileName"] = Path.GetFileName(package.Path),
            ["setupFilePath"] = package.SetupFile,
            ["installCommandLine"] = app.InstallCommand,
            ["uninstallCommandLine"] = app.UninstallCommand,
            ["applicableArchitectures"] = app.Architecture == PackageArchitecture.X64 ? "x64" : "x86,x64",
            ["minimumSupportedOperatingSystem"] = new JsonObject { ["v10_1607"] = true },
            ["installExperience"] = new JsonObject
            {
                ["runAsAccount"] = app.Context == InstallContext.System ? "system" : "user",
                ["deviceRestartBehavior"] = app.RestartBehavior.GraphValue(),
                ["maxRunTimeInMinutes"] = 60
            },
            ["returnCodes"] = new JsonArray(
                ReturnCode(0, "success"), ReturnCode(1707, "success"), ReturnCode(3010, "softReboot"),
                ReturnCode(1641, "hardReboot"), ReturnCode(1618, "retry")),
            ["rules"] = new JsonArray(new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppPowerShellScriptRule",
                ["ruleType"] = "detection",
                ["enforceSignatureCheck"] = false,
                ["runAs32Bit"] = app.RunDetectionAs32Bit,
                ["scriptContent"] = Convert.ToBase64String(detection),
                ["operationType"] = "notConfigured",
                ["operator"] = "notConfigured"
            })
        };
        if (!string.IsNullOrWhiteSpace(privacyUrl)) body["privacyInformationUrl"] = privacyUrl;
        if (project.CompanyPortalLogoPng is { Length: > 0 } logo)
            body["largeIcon"] = new JsonObject { ["type"] = "image/png", ["value"] = Convert.ToBase64String(logo) };
        return body;
    }

    private static JsonObject ReturnCode(int code, string type) => new() { ["returnCode"] = code, ["type"] = type };

    /// <summary>
    /// Polls the content file until uploadState is &lt;prefix&gt;Success; fails on &lt;prefix&gt;Failed, a timed-out state or
    /// <see cref="StageTimeout"/>. Every state change is logged, and while waiting a line every 15 seconds.
    /// </summary>
    private async Task<JsonObject> WaitForStateAsync(string filePath, string prefix, IProgress<string>? progress, CancellationToken ct, TimeSpan? timeout = null)
    {
        var limit = timeout ?? StageTimeout;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var lastState = string.Empty;
        var lastReport = TimeSpan.Zero;
        var poll = 0;
        while (true)
        {
            var file = await _graph.GetAsync(filePath, ct).ConfigureAwait(false);
            var state = file["uploadState"]?.GetValue<string>() ?? "(no state)";
            if (state.Equals(prefix + "Success", StringComparison.OrdinalIgnoreCase)) return file;
            if (state.EndsWith("Failed", StringComparison.OrdinalIgnoreCase) || state.EndsWith("TimedOut", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Intune reported '{state}' for the app content after {watch.Elapsed.TotalSeconds:N0} s.");
            if (state != lastState || watch.Elapsed - lastReport >= TimeSpan.FromSeconds(15))
            {
                progress?.Report($"Intune state: {state} ({watch.Elapsed.TotalSeconds:N0} s)");
                lastState = state;
                lastReport = watch.Elapsed;
            }
            if (watch.Elapsed >= limit)
                throw new TimeoutException($"Intune stayed in '{state}' for {limit.TotalMinutes:N0} minutes ({prefix}). Try the upload again later.");
            var delay = TimeSpan.FromSeconds(++poll);
            await Task.Delay(delay < PollInterval ? delay : PollInterval, ct).ConfigureAwait(false);
        }
    }

    // Intune checks the whole content after the upload. Giving up too early removes the app and wastes a transfer of
    // several GB, so a large archive gets more time: 4 minutes per GB on top of the normal limit.
    internal TimeSpan CommitTimeout(long size) => StageTimeout + TimeSpan.FromMinutes(4 * (size / 1073741824d));

    /// <summary>Blocks sent at the same time. One TCP connection to a distant storage account is limited by its round trip.</summary>
    public int ParallelBlocks { get; init; } = 24;

    // Balance the final wave as well. A small remainder otherwise leaves one connection doing most of the work.
    internal static (int Count, int Size) BlockLayout(long size, int parallel)
    {
        var maxParallel = Math.Clamp(parallel, 1, 32);
        var minimum = Math.Max(1, (size + MaxChunkSize - 1) / MaxChunkSize);
        var useful = Math.Max(1, size / (256 * 1024));
        var waves = (minimum + maxParallel - 1) / maxParallel;
        var count = checked((int)Math.Min(useful, waves * maxParallel));
        return (count, (int)Math.Max(1, (size + count - 1) / count));
    }

    /// <summary>
    /// Azure Storage block blob upload with the SAS URI: Put Block per chunk (several in parallel, each with
    /// stall detection and retries), then Put Block List in order. Progress for the whole file every 2 seconds.
    /// </summary>
    private async Task UploadBlocksAsync(string filePath, string storageUri, string file, long size, IProgress<string>? progress, CancellationToken ct)
    {
        var (total, chunkSize) = BlockLayout(size, ParallelBlocks);
        var host = new Uri(storageUri).Host;
        using var address = new StorageAddress(this, storageUri, progress, async token =>
        {
            progress?.Report("Renewing the Azure Storage address…");
            await _graph.PostAsync($"{filePath}/renewUpload", [], token).ConfigureAwait(false);
            return Value(await WaitForStateAsync(filePath, "azureStorageUriRenewal", progress, token).ConfigureAwait(false), "azureStorageUri");
        });
        var blockIds = Enumerable.Range(0, total).Select(i => Convert.ToBase64String(Encoding.ASCII.GetBytes(i.ToString("000000")))).ToArray();
        var parallel = Math.Clamp(ParallelBlocks, 1, Math.Min(32, total));
        progress?.Report($"Uploading {size / 1048576.0:N1} MB to Azure Storage ({host}) in {total} block(s), {parallel} at a time…");

        var counter = new UploadCounter();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var reporterStop = new CancellationTokenSource();
        var reporter = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), reporterStop.Token).ConfigureAwait(false);
                    var sent = counter.Total;
                    var confirmed = counter.Confirmed;
                    progress?.Report($"{sent / 1048576.0:N1} of {size / 1048576.0:N1} MB sent, {confirmed / 1048576.0:N1} MB confirmed by Azure " +
                                     $"({counter.Done}/{total} blocks, {confirmed / 1024.0 / Math.Max(0.1, watch.Elapsed.TotalSeconds):N0} KB/s confirmed)");
                }
            }
            catch (OperationCanceledException) { }
        });

        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, total), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (index, token) =>
                {
                    var offset = (long)index * chunkSize;
                    var length = (int)Math.Min(chunkSize, size - offset);
                    var buffer = new byte[length];
                    var read = 0;
                    while (read < length)
                    {
                        var n = await RandomAccess.ReadAsync(handle, buffer.AsMemory(read), offset + read, token).ConfigureAwait(false);
                        if (n == 0) throw new IOException("The encrypted content ended early.");
                        read += n;
                    }

                    if (address.Age >= RenewAfter) await address.RenewAsync(address.Uri, token).ConfigureAwait(false);

                    await PutBlockAsync(address, host, blockIds[index], index, total, buffer, counter, progress, token).ConfigureAwait(false);
                    Interlocked.Increment(ref counter.Done);
                    counter.Confirm(length);
                }).ConfigureAwait(false);
        }
        finally
        {
            reporterStop.Cancel();
            await reporter.ConfigureAwait(false);
        }
        progress?.Report($"All {total} block(s) sent in {watch.Elapsed.TotalSeconds:N0} s ({size / 1024.0 / Math.Max(0.1, watch.Elapsed.TotalSeconds):N0} KB/s).");

        var list = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockList>");
        foreach (var block in blockIds) list.Append("<Latest>").Append(block).Append("</Latest>");
        list.Append("</BlockList>");
        // Everything has been sent: one failed request here should not waste the whole transfer.
        for (var attempt = 1; ; attempt++)
        {
            string reason;
            var current = address.Uri;
            try
            {
                using var commit = new HttpRequestMessage(HttpMethod.Put, $"{current}&comp=blocklist")
                {
                    Content = new StringContent(list.ToString(), Encoding.UTF8, "application/xml")
                };
                using var result = await http.SendAsync(commit, ct).ConfigureAwait(false);
                if (result.IsSuccessStatusCode) return;
                reason = await StorageErrorAsync(result, ct).ConfigureAwait(false);
                if (result.StatusCode == System.Net.HttpStatusCode.Forbidden && await address.WaitAsync(current, reason, ct).ConfigureAwait(false))
                {
                    attempt--;
                    continue;
                }
                if (attempt >= BlockAttempts || (int)result.StatusCode is not (408 or 429 or >= 500 and < 600))
                    throw new InvalidOperationException($"Azure Storage refused the block list: {reason}");
            }
            catch (HttpRequestException ex) when (attempt < BlockAttempts) { reason = ex.Message; }
            progress?.Report($"Completing the transfer failed ({reason}), retrying ({attempt + 1}/{BlockAttempts})…");
            await Task.Delay(TimeSpan.FromSeconds(attempt * 2) * (StallTimeout < TimeSpan.FromSeconds(5) ? 0 : 1), ct).ConfigureAwait(false);
        }
    }

    private sealed class UploadCounter
    {
        private long _total;
        public int Done;
        public long Total => Interlocked.Read(ref _total);
        public void Add(long bytes) => Interlocked.Add(ref _total, bytes);
        private long _confirmed;
        public long Confirmed => Interlocked.Read(ref _confirmed);
        public void Confirm(long bytes) => Interlocked.Add(ref _confirmed, bytes);
    }

    /// <summary>
    /// The signed upload address, shared by all parallel blocks. It refers to an access policy on the storage container, and
    /// Azure needs up to about 30 seconds before it knows a new policy. Until then a good address is refused with 403
    /// ("SAS identifier cannot be found"). A large app doesn't notice: its first block takes longer than that to send.
    /// </summary>
    private sealed class StorageAddress(IntuneUploader owner, string uri, IProgress<string>? progress, Func<CancellationToken, Task<string>> renew) : IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly System.Diagnostics.Stopwatch _age = System.Diagnostics.Stopwatch.StartNew();
        private string _uri = uri;
        private System.Diagnostics.Stopwatch? _refused;
        private TimeSpan _nextReport;
        private bool _renewTried;

        public string Uri => Volatile.Read(ref _uri);
        public TimeSpan Age => _age.Elapsed;

        /// <summary>Asks for a new address, unless another block already replaced <paramref name="current"/>.</summary>
        public async Task RenewAsync(string current, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Uri == current) await ReplaceAsync(ct).ConfigureAwait(false);
            }
            finally { _lock.Release(); }
        }

        private async Task ReplaceAsync(CancellationToken ct)
        {
            Volatile.Write(ref _uri, await renew(ct).ConfigureAwait(false));
            _age.Restart();
            _refused = null;
        }

        public async Task AcceptedAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _refused) is null) return;
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            _refused = null;
            _renewTried = false;
            _lock.Release();
        }

        /// <summary>After a 403: waits until the request can be tried again. False when it has taken too long.</summary>
        public async Task<bool> WaitAsync(string rejected, string reason, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Uri != rejected) return true;
                if (_refused is null)
                {
                    _refused = System.Diagnostics.Stopwatch.StartNew();
                    _nextReport = TimeSpan.Zero;
                }
                var waited = _refused.Elapsed;
                if (waited >= owner.AddressGiveUp) return false;
                if (waited >= _nextReport)
                {
                    progress?.Report(waited < TimeSpan.FromSeconds(1)
                        ? $"Azure Storage does not know the new upload address yet ({reason}). This can take about 30 seconds; trying again…"
                        : $"Still waiting for Azure Storage to accept the upload address ({waited.TotalSeconds:N0} s)…");
                    _nextReport = waited + TimeSpan.FromSeconds(10);
                }
                // An old address has probably expired. A new one only needs time: Intune refuses to renew it that early.
                if (!_renewTried && (Age >= owner.RenewAfter || waited >= owner.AddressPatience))
                {
                    _renewTried = true;
                    try
                    {
                        await ReplaceAsync(ct).ConfigureAwait(false);
                        return true;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or TimeoutException or GraphException or InvalidDataException)
                    {
                        progress?.Report($"No new address ({ex.Message}) Trying the current one again…");
                    }
                }
            }
            finally { _lock.Release(); }
            await Task.Delay(owner.AddressPause, ct).ConfigureAwait(false);
            return true;
        }

        public void Dispose() => _lock.Dispose();
    }

    /// <summary>Status plus Azure's own explanation, for example that the address is not valid yet. Never the address itself.</summary>
    private static async Task<string> StorageErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (body.TrimStart('\uFEFF', ' ') is not ['<', ..] xml) return text;
            var root = System.Xml.Linq.XDocument.Parse(xml).Root;
            var code = root?.Element("Code")?.Value;
            var detail = root?.Element("AuthenticationErrorDetail")?.Value.Split('\n')[0].Trim();
            if (!string.IsNullOrEmpty(code)) text += $" [{code}]";
            if (!string.IsNullOrEmpty(detail) && !detail.Contains("sig=", StringComparison.OrdinalIgnoreCase))
                text += $" {(detail.Length > 250 ? detail[..250] + "…" : detail)}";
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or HttpRequestException or IOException) { }
        return text;
    }

    private async Task PutBlockAsync(StorageAddress address, string host, string blockId, int index, int total, byte[] buffer,
        UploadCounter counter, IProgress<string>? progress, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var content = new ProgressContent(buffer, counter);
            using var watchdog = StartWatchdog(content, stall);
            var uri = address.Uri;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, $"{uri}&comp=block&blockid={Uri.EscapeDataString(blockId)}")
                {
                    Content = content,
                    Version = System.Net.HttpVersion.Version11
                };
                request.Headers.ExpectContinue = false;
                using var response = await http.SendAsync(request, stall.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    await address.AcceptedAsync(ct).ConfigureAwait(false);
                    return;
                }
                var status = (int)response.StatusCode;
                var reason = await StorageErrorAsync(response, ct).ConfigureAwait(false);
                if (status == 403)
                {
                    counter.Add(-content.Sent);
                    watchdog.Cancel();
                    if (!await address.WaitAsync(uri, reason, ct).ConfigureAwait(false))
                        throw new InvalidOperationException($"Azure Storage kept refusing the upload address: {reason}");
                    attempt--; // waiting for the address is not a failed transfer
                    continue;
                }
                if (attempt >= BlockAttempts || status is not (408 or 429 or >= 500 and < 600))
                    throw new InvalidOperationException($"Azure Storage refused block {index + 1}/{total}: {reason}");
                counter.Add(-content.Sent);
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow)
                    ?? TimeSpan.FromSeconds(Math.Min(10, attempt * 2)) * (StallTimeout < TimeSpan.FromSeconds(5) ? 0 : 1);
                progress?.Report($"Block {index + 1}/{total} failed ({reason}), retrying ({attempt + 1}/{BlockAttempts})…");
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
            {
                counter.Add(-content.Sent);
                var reason = ex is not TaskCanceledException ? ex.Message
                    : content.Completed ? $"all {content.Sent / 1048576.0:N1} MB sent, but no answer from Azure Storage within {ResponseTimeout.TotalMinutes:N0} min"
                    : $"no data could be sent for {StallTimeout.TotalSeconds:N0} s (after {content.Sent / 1048576.0:N1} MB)";
                if (attempt == BlockAttempts)
                    throw new InvalidOperationException(
                        $"The upload to Azure Storage ({host}) failed after {BlockAttempts} attempts for block {index + 1}: {reason}. Check whether a firewall, proxy or TLS inspection " +
                        "blocks or slows down *.blob.core.windows.net from this PC.", ex);
                progress?.Report($"Block {index + 1}/{total} failed ({reason}), retrying ({attempt + 1}/{BlockAttempts})…");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, attempt * 2)) * (StallTimeout < TimeSpan.FromSeconds(5) ? 0 : 1), ct).ConfigureAwait(false);
            }
            finally
            {
                watchdog.Cancel();
                content.Dispose();
            }
        }
    }

    /// <summary>Cancels <paramref name="stall"/> when the content has made no progress for <see cref="StallTimeout"/>.</summary>
    private CancellationTokenSource StartWatchdog(ProgressContent content, CancellationTokenSource stall)
    {
        var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(2000, Math.Max(50, StallTimeout.TotalMilliseconds / 4))), stop.Token).ConfigureAwait(false);
                    var limit = content.Completed ? ResponseTimeout : StallTimeout;
                    if (DateTime.UtcNow - content.LastActivityUtc > limit) { stall.Cancel(); return; }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
        return stop;
    }

    /// <summary>Request body that adds what it sends to the shared counter and records when data last moved.</summary>
    private sealed class ProgressContent(byte[] buffer, UploadCounter counter) : HttpContent
    {
        private const int Slice = 64 * 1024;
        public long Sent { get; private set; }
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

        /// <summary>All bytes written; from here on only the answer of Azure Storage is awaited.</summary>
        public bool Completed { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            counter.Add(-Sent);
            Sent = 0;
            Completed = false;
            LastActivityUtc = DateTime.UtcNow;
            while (Sent < buffer.Length)
            {
                var size = (int)Math.Min(Slice, buffer.Length - Sent);
                await stream.WriteAsync(buffer.AsMemory((int)Sent, size), cancellationToken).ConfigureAwait(false);
                Sent += size;
                counter.Add(size);
                LastActivityUtc = DateTime.UtcNow;
            }
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            LastActivityUtc = DateTime.UtcNow;
            Completed = true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override bool TryComputeLength(out long length)
        {
            length = buffer.Length;
            return true;
        }
    }

    private static string Value(JsonObject json, string name) =>
        json[name]?.GetValue<string>() ?? throw new InvalidDataException($"Microsoft Graph did not return '{name}'.");
}
