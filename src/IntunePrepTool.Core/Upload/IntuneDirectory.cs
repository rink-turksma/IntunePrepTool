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

        progress?.Report($"Setting {assignments.Count} assignment(s)…");
        try
        {
            await _graph.PostAsync($"deviceAppManagement/mobileApps/{appId}/assign", new JsonObject
            {
                ["mobileAppAssignments"] = new JsonArray(assignments.Select(a => (JsonNode)Body(a)).ToArray())
            }, ct).ConfigureAwait(false);

            var actual = await _graph.GetAsync($"deviceAppManagement/mobileApps/{appId}/assignments", ct).ConfigureAwait(false);
            var present = (actual["value"]?.AsArray() ?? []).OfType<JsonObject>().Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lines = assignments.Select(a => (present.Contains(Key(a)) ? "OK      " : "MISSING ") + a.Description).ToList();
            var ok = assignments.All(a => present.Contains(Key(a)));
            foreach (var line in lines) progress?.Report(line);
            return new StepResult(ok, lines, ok ? null : "Intune did not keep every assignment.");
        }
        catch (GraphException ex)
        {
            progress?.Report($"Setting the assignments failed: {ex.Message}");
            var hint = ex.Status == System.Net.HttpStatusCode.Forbidden ? " Use Tenants → Update permissions." : string.Empty;
            return new StepResult(false, assignments.Select(a => "FAILED  " + a.Description).ToList(), ex.Message + hint);
        }
    }

    internal static JsonObject Body(AppAssignment assignment)
    {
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
        return new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.mobileAppAssignment",
            ["intent"] = assignment.Intent switch
            {
                AssignmentIntent.Available => "available",
                AssignmentIntent.Uninstall => "uninstall",
                _ => "required"
            },
            ["target"] = target,
            ["settings"] = new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppAssignmentSettings",
                ["notifications"] = assignment.Notifications switch
                {
                    AssignmentNotifications.ShowReboot => "showReboot",
                    AssignmentNotifications.HideAll => "hideAll",
                    _ => "showAll"
                },
                ["deliveryOptimizationPriority"] = "notConfigured",
                ["installTimeSettings"] = null,
                ["restartSettings"] = null
            }
        };
    }

    /// <summary>Identity of an assignment for the read-back check: target type, group and filter.</summary>
    private static string Key(AppAssignment assignment) => Key((JsonObject)Body(assignment)["target"]!.DeepClone());

    private static string Key(JsonObject assignmentOrTarget)
    {
        var target = assignmentOrTarget["target"] as JsonObject ?? assignmentOrTarget;
        var type = target["@odata.type"]?.GetValue<string>() ?? string.Empty;
        var filter = target["deviceAndAppManagementAssignmentFilterId"]?.GetValue<string>();
        return $"{type}|{target["groupId"]?.GetValue<string>()}|{(string.IsNullOrEmpty(filter) || filter == Guid.Empty.ToString() ? null : filter)}";
    }
}
