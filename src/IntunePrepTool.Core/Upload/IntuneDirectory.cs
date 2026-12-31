using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.Core.Upload;

/// <summary>An Entra group to assign to.</summary>
public sealed record EntraGroup(string Id, string DisplayName, string? Description, bool Dynamic, bool Security, bool Microsoft365)
{
    public string Kind => (Microsoft365 ? "Microsoft 365" : Security ? "Security" : "Distribution") + (Dynamic ? ", dynamic" : ", assigned");

    public override string ToString() => DisplayName;
}

/// <summary>Another app that an app in Intune replaces or needs.</summary>
/// <param name="Replace">Only when it supersedes: Intune uninstalls the other app first.</param>
public sealed record AppRelation(bool Supersedes, string TargetId, string Name, bool Replace = false);

/// <summary>An Intune assignment filter (device filter) for Windows.</summary>
public sealed record AssignmentFilter(string Id, string DisplayName, string? Rule)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Looks up what assignments need (Entra groups, Windows device filters) and sets the assignments of an app.
/// Needs Group.Read.All, DeviceManagementConfiguration.Read.All and DeviceManagementApps.ReadWrite.All.
/// </summary>
public sealed class IntuneDirectory(HttpClient http, string accessToken)
{
    private readonly GraphApi _graph = new(http, accessToken, GraphApi.BetaUrl);

    /// <summary>Groups whose name starts with <paramref name="text"/> (or the first groups when empty), sorted by name.</summary>
    public async Task<IReadOnlyList<EntraGroup>> SearchGroupsAsync(string? text, CancellationToken ct, int max = 100)
    {
        const string select = "$select=id,displayName,description,groupTypes,securityEnabled,mailEnabled";
        var query = string.IsNullOrWhiteSpace(text)
            ? $"groups?{select}&$top={max}"
            : $"groups?$filter=startswith(displayName,'{Uri.EscapeDataString(text.Trim().Replace("'", "''"))}')&{select}&$top={max}";
        var page = await _graph.GetAsync(query, ct).ConfigureAwait(false);
        return (page["value"]?.AsArray() ?? [])
            .OfType<JsonObject>()
            .Select(g =>
            {
                var types = g["groupTypes"]?.AsArray().Select(t => t?.GetValue<string>()).ToList() ?? [];
                return new EntraGroup(
                    g["id"]!.GetValue<string>(),
                    g["displayName"]?.GetValue<string>() ?? "(no name)",
                    g["description"]?.GetValue<string>(),
                    types.Contains("DynamicMembership"),
                    g["securityEnabled"]?.GetValue<bool>() == true,
                    types.Contains("Unified"));
            })
            .OrderBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The current name of each group, or null when the tenant has no such group. Other errors are thrown.</summary>
    public async Task<IReadOnlyDictionary<string, string?>> FindGroupsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var names = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
            try { names[id] = (await _graph.GetAsync($"groups/{Uri.EscapeDataString(id)}?$select=id,displayName", ct).ConfigureAwait(false))["displayName"]?.ToString() ?? id; }
            catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { names[id] = null; }
        return names;
    }

    /// <summary>Intune assignment filters for Windows devices (platform windows10AndLater, managed devices).</summary>
    public async Task<IReadOnlyList<AssignmentFilter>> ListWindowsFiltersAsync(CancellationToken ct)
    {
        var filters = new List<AssignmentFilter>();
        string? next = "deviceManagement/assignmentFilters";
        while (next is not null)
        {
            var page = await _graph.GetAsync(next, ct).ConfigureAwait(false);
            foreach (var filter in (page["value"]?.AsArray() ?? []).OfType<JsonObject>())
            {
                if (!string.Equals(filter["platform"]?.GetValue<string>(), "windows10AndLater", StringComparison.OrdinalIgnoreCase)) continue;
                var management = filter["assignmentFilterManagementType"]?.GetValue<string>();
                if (management is not null && !string.Equals(management, "devices", StringComparison.OrdinalIgnoreCase)) continue;
                filters.Add(new AssignmentFilter(filter["id"]!.GetValue<string>(), filter["displayName"]?.GetValue<string>() ?? "(no name)",
                    filter["rule"]?.GetValue<string>()));
            }
            next = page["@odata.nextLink"]?.GetValue<string>();
        }
        return filters.OrderBy(f => f.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Sets the assignments of an app (replaces existing ones) and reads them back to confirm each one.
    /// Never throws for Graph errors: the result says what happened.
    /// </summary>
    public async Task<StepResult> AssignAsync(string appId, IReadOnlyList<AppAssignment> assignments, IProgress<string>? progress, CancellationToken ct)
    {
        var problems = assignments.SelectMany(a => a.Validate().Select(e => $"{a.Description}: {e}")).ToList();
        if (problems.Count > 0) return new StepResult(false, problems.Select(p => "INVALID " + p).ToList(), "Some assignments are not valid.");

        progress?.Report(assignments.Count == 0 ? "Removing all assignments…" : $"Setting {assignments.Count} assignment(s)…");
        try
        {
            await _graph.PostAsync($"deviceAppManagement/mobileApps/{appId}/assign", new JsonObject
            {
                ["mobileAppAssignments"] = new JsonArray(assignments.Select(a => (JsonNode)Body(a)).ToArray())
            }, ct).ConfigureAwait(false);

            return await VerifyAssignmentsAsync(appId, assignments, progress, ct).ConfigureAwait(false);
        }
        catch (GraphException ex)
        {
            progress?.Report($"Setting the assignments failed: {ex.Message}");
            var hint = ex.Status == System.Net.HttpStatusCode.Forbidden ? " Use Tenants → Update permissions." : string.Empty;
            return new StepResult(false, assignments.Select(a => "FAILED  " + a.Description).ToList(), ex.Message + hint);
        }
    }

    /// <summary>All assignment rows of an app, or the reason why the list could not be read completely.</summary>
    private async Task<(List<JsonObject> Rows, string? Problem)> ReadRowsAsync(string appId, CancellationToken ct)
    {
        var rows = new List<JsonObject>();
        try
        {
            var endpoint = $"{GraphApi.BetaUrl}deviceAppManagement/mobileApps/{Uri.EscapeDataString(appId)}/assignments";
            var next = endpoint;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!visited.Add(next)) return ([], "Intune repeated an assignment page.");
                var page = await _graph.GetAsync(next, ct).ConfigureAwait(false);
                if (page["value"] is not JsonArray items) return ([], "Missing assignment list.");
                foreach (var row in items)
                {
                    if (row is not JsonObject item || item["target"] is not JsonObject || item["intent"] is null)
                        return ([], "Invalid assignment in the response.");
                    rows.Add(item);
                }
                if (page["@odata.nextLink"] is not { } link) return (rows, null);
                // Only pass the bearer token to this app's assignment endpoint. Keep the opaque query intact.
                if (link is not JsonValue value || !value.TryGetValue<string>(out var url) ||
                    !url.StartsWith(endpoint + "?", StringComparison.OrdinalIgnoreCase) || url.Contains('#'))
                    return ([], "Invalid link to the next assignment page.");
                next = url;
            }
        }
        catch (GraphException ex) { return ([], $"Intune returned HTTP {(int)ex.Status} while reading assignments."); }
        catch (HttpRequestException) { return ([], "Network error while reading assignments."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ([], "Assignment verification timed out."); }
        catch (System.Text.Json.JsonException) { return ([], "Invalid JSON in the assignment response."); }
    }

    /// <summary>Read-only verification. Compare only after every page has been received.</summary>
    public async Task<StepResult> VerifyAssignmentsAsync(string appId, IReadOnlyList<AppAssignment> assignments,
        IProgress<string>? progress, CancellationToken ct)
    {
        var (remaining, problem) = await ReadRowsAsync(appId, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            var line = "INCOMPLETE  " + problem;
            progress?.Report(line);
            return new StepResult(false, [line], "Could not verify the full assignment list. Check Intune before retrying.");
        }
        remaining.RemoveAll(FromPolicySet);
        var lines = new List<string>();
        var ok = true;
        foreach (var assignment in assignments)
        {
            var expected = Key(assignment);
            var index = remaining.FindIndex(row => string.Equals(Key(row), expected, StringComparison.OrdinalIgnoreCase));
            // What came from Intune unchanged goes back as it was. Only check the settings that this app sent itself.
            var kept = index >= 0 && (assignment is { Source: not null, Edited: false } || AssignmentSettings.Kept(remaining[index], assignment));
            if (index >= 0) remaining.RemoveAt(index);
            ok &= kept;
            lines.Add((kept ? "OK      " : index >= 0 ? "SETTINGS DIFFER  " : "MISSING ") + assignment.Description);
        }
        foreach (var extra in remaining)
        {
            ok = false;
            lines.Add($"UNEXPECTED  {extra["intent"]} · {extra["target"]?["@odata.type"]} {extra["target"]?["groupId"]}".TrimEnd());
        }
        foreach (var line in lines) progress?.Report(line);
        return new StepResult(ok, lines, ok ? null : "The assignments returned by Intune do not match the requested list.");
    }

    /// <summary>Name and version of an app now, or null when it is no longer in Intune.</summary>
    public async Task<TenantApp?> FindAppAsync(string appId, CancellationToken ct)
    {
        try
        {
            var app = await _graph.GetAsync($"deviceAppManagement/mobileApps/{Uri.EscapeDataString(appId)}", ct).ConfigureAwait(false);
            return new TenantApp(appId, app["displayName"]?.ToString() ?? "(no name)", app["displayVersion"]?.ToString(), app["publisher"]?.ToString());
        }
        catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>Win32 apps with this text in their notes.</summary>
    /// <returns>Per app the notes, and whether Intune has its content.</returns>
    public async Task<IReadOnlyList<(TenantApp App, string Notes, bool Published)>> FindByNotesAsync(string text, CancellationToken ct)
    {
        var found = new List<(TenantApp, string, bool)>();
        string? next = "deviceAppManagement/mobileApps?$filter=isof('microsoft.graph.win32LobApp')";
        while (next is not null)
        {
            var page = await _graph.GetAsync(next, ct).ConfigureAwait(false);
            if (page["value"] is not JsonArray rows) throw new InvalidDataException("Intune returned an incomplete list of apps.");
            foreach (var app in rows.OfType<JsonObject>())
                if (app["id"]?.ToString() is { } id && app["notes"]?.ToString() is { } notes && notes.Contains(text, StringComparison.OrdinalIgnoreCase))
                    found.Add((new(id, app["displayName"]?.ToString() ?? "(no name)", app["displayVersion"]?.ToString(), app["publisher"]?.ToString()), notes,
                        app["publishingState"]?.ToString() != "notPublished"));
            next = page["@odata.nextLink"]?.ToString();
        }
        return found;
    }

    /// <summary>The apps that this app replaces or depends on. Not the apps that refer to this one.</summary>
    public async Task<IReadOnlyList<AppRelation>> ReadRelationsAsync(string appId, CancellationToken ct)
    {
        var page = await _graph.GetAsync($"deviceAppManagement/mobileApps/{Uri.EscapeDataString(appId)}/relationships", ct).ConfigureAwait(false);
        if (page["value"] is not JsonArray rows || page["@odata.nextLink"] is not null) throw new InvalidDataException("Intune returned an incomplete list of relationships.");
        return rows.OfType<JsonObject>().Where(r => r["targetType"]?.ToString() != "parent").Select(r => new AppRelation(
            r["@odata.type"]?.ToString().Contains("Supersedence", StringComparison.OrdinalIgnoreCase) == true, r["targetId"]?.ToString() ?? "",
            $"{r["targetDisplayName"] ?? r["targetId"]} {r["targetDisplayVersion"]}".Trim(),
            r["supersedenceType"]?.ToString().Equals("replace", StringComparison.OrdinalIgnoreCase) == true)).ToArray();
    }

    /// <summary>The current assignments of an app, with the names of groups and filters. Nothing changes in Intune.</summary>
    /// <param name="policySets">Also those that come from a policy set. They cannot be changed here.</param>
    public async Task<IReadOnlyList<AppAssignment>> ReadAssignmentsAsync(string appId, IReadOnlyList<AssignmentFilter> filters, CancellationToken ct,
        bool policySets = false)
    {
        var (rows, problem) = await ReadRowsAsync(appId, ct).ConfigureAwait(false);
        if (problem is not null) throw new InvalidDataException(problem);
        var result = new List<AppAssignment>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(r => policySets || !FromPolicySet(r)))
        {
            var target = row["target"]!.AsObject();
            var type = target["@odata.type"]?.ToString() ?? string.Empty;
            var group = target["groupId"]?.ToString();
            if (group is not null && !names.ContainsKey(group)) names[group] = await GroupNameAsync(group, ct).ConfigureAwait(false);
            var filter = target["deviceAndAppManagementAssignmentFilterId"]?.ToString();
            if (string.IsNullOrEmpty(filter) || filter == Guid.Empty.ToString()) filter = null;
            result.Add(new AppAssignment
            {
                Source = row,
                Intent = row["intent"]!.ToString().ToLowerInvariant() switch
                {
                    "uninstall" => AssignmentIntent.Uninstall,
                    "required" => AssignmentIntent.Required,
                    _ => AssignmentIntent.Available
                },
                Target = type.EndsWith("allDevicesAssignmentTarget", StringComparison.OrdinalIgnoreCase) ? AssignmentTargetKind.AllDevices
                    : type.EndsWith("allLicensedUsersAssignmentTarget", StringComparison.OrdinalIgnoreCase) ? AssignmentTargetKind.AllUsers
                    : AssignmentTargetKind.DeviceGroup,
                GroupId = group,
                GroupName = group is null ? null : names[group],
                Exclude = type.EndsWith("exclusionGroupAssignmentTarget", StringComparison.OrdinalIgnoreCase),
                FilterId = filter,
                FilterName = filter is null ? null : filters.FirstOrDefault(f => f.Id == filter)?.DisplayName,
                FilterMode = target["deviceAndAppManagementAssignmentFilterType"]?.ToString() == "exclude" ? AssignmentFilterMode.Exclude : AssignmentFilterMode.Include
            });
            AssignmentSettings.Read(row["settings"] as JsonObject, result[^1]);
        }
        return result;
    }

    private async Task<string> GroupNameAsync(string id, CancellationToken ct)
    {
        try { return (await _graph.GetAsync($"groups/{Uri.EscapeDataString(id)}?$select=id,displayName", ct).ConfigureAwait(false))["displayName"]?.ToString() ?? id; }
        catch (GraphException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { return $"{id} (deleted group)"; }
        catch (GraphException) { return id; }
    }

    /// <summary>
    /// Saves a changed list for an app that is already in Intune. Intune replaces the whole list, so nothing is
    /// written when somebody else changed it after <paramref name="loaded"/> was read.
    /// </summary>
    public async Task<StepResult> SaveAssignmentsAsync(string appId, IReadOnlyList<AppAssignment> loaded, IReadOnlyList<AppAssignment> wanted,
        IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Checking that nobody else changed the assignments…");
        var (now, problem) = await ReadRowsAsync(appId, ct).ConfigureAwait(false);
        if (problem is not null) return new StepResult(false, ["INCOMPLETE  " + problem], "Nothing was changed: the current assignments could not be read.");
        static IEnumerable<string> State(IEnumerable<JsonObject> rows) => rows.Select(r => Sent(r).ToJsonString()).Order(StringComparer.Ordinal);
        var policySets = now.RemoveAll(FromPolicySet);
        if (!State(now).SequenceEqual(State(loaded.Select(a => a.Source!))))
            return new StepResult(false, [], "Nothing was changed: the assignments were changed in Intune after you opened them. Open them again.");
        var result = await AssignAsync(appId, wanted, progress, ct).ConfigureAwait(false);
        if (policySets == 0) return result;
        var (after, unread) = await ReadRowsAsync(appId, ct).ConfigureAwait(false);
        return unread is null && after.Count(FromPolicySet) >= policySets ? result
            : new StepResult(false, result.Lines, "Assignments that come from a policy set could not be confirmed. Check Intune → Policy sets.");
    }

    /// <summary>Assignments of a policy set are managed there; they are neither shown nor sent.</summary>
    private static bool FromPolicySet(JsonObject row) => string.Equals(row["source"]?.ToString(), "policySets", StringComparison.OrdinalIgnoreCase);

    /// <summary>The parts of a row that are sent back.</summary>
    private static JsonObject Sent(JsonObject row) => new()
    {
        ["@odata.type"] = "#microsoft.graph.mobileAppAssignment",
        ["intent"] = row["intent"]?.DeepClone(), ["target"] = row["target"]?.DeepClone(), ["settings"] = row["settings"]?.DeepClone()
    };

    internal static JsonObject Body(AppAssignment assignment)
    {
        if (assignment is { Source: { } source, Edited: false }) return Sent(source);
        var target = new JsonObject
        {
            ["@odata.type"] = assignment.Target switch
            {
                AssignmentTargetKind.AllDevices => "#microsoft.graph.allDevicesAssignmentTarget",
                AssignmentTargetKind.AllUsers => "#microsoft.graph.allLicensedUsersAssignmentTarget",
                _ when assignment.Exclude => "#microsoft.graph.exclusionGroupAssignmentTarget",
                _ => "#microsoft.graph.groupAssignmentTarget"
            }
        };
        if (assignment.IsGroup) target["groupId"] = assignment.GroupId;
        if (assignment.FilterId is not null && assignment.CanUseFilter)
        {
            target["deviceAndAppManagementAssignmentFilterId"] = assignment.FilterId;
            target["deviceAndAppManagementAssignmentFilterType"] = assignment.FilterMode == AssignmentFilterMode.Include ? "include" : "exclude";
        }
        var settings = AssignmentSettings.Write(assignment.Source?["settings"] as JsonObject, assignment);
        return new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.mobileAppAssignment",
            ["intent"] = assignment.Intent switch
            {
                AssignmentIntent.Available when assignment.Source?["intent"]?.ToString() == "availableWithoutEnrollment" => "availableWithoutEnrollment",
                AssignmentIntent.Available => "available",
                AssignmentIntent.Uninstall => "uninstall",
                _ => "required"
            },
            ["target"] = target,
            ["settings"] = settings
        };
    }

    /// <summary>The same target can also receive a different intent or an inverted filter.</summary>
    private static string Key(AppAssignment assignment) => Key(Body(assignment));

    private static string Key(JsonObject assignment)
    {
        if (assignment["target"] is not JsonObject target) return string.Empty;
        var type = target["@odata.type"]?.GetValue<string>() ?? string.Empty;
        var filter = target["deviceAndAppManagementAssignmentFilterId"]?.GetValue<string>();
        if (filter == Guid.Empty.ToString()) filter = null;
        var mode = string.IsNullOrEmpty(filter) ? null : target["deviceAndAppManagementAssignmentFilterType"]?.GetValue<string>();
        return $"{assignment["intent"]}|{type}|{target["groupId"]}|{filter}|{mode}";
    }
}
