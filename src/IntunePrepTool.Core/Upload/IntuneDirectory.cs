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

            return await VerifyAssignmentsAsync(appId, assignments, progress, ct).ConfigureAwait(false);
        }
        catch (GraphException ex)
        {
            progress?.Report($"Setting the assignments failed: {ex.Message}");
            var hint = ex.Status == System.Net.HttpStatusCode.Forbidden ? " Use Tenants → Update permissions." : string.Empty;
            return new StepResult(false, assignments.Select(a => "FAILED  " + a.Description).ToList(), ex.Message + hint);
        }
    }

    /// <summary>Read-only verification. Compare only after every page has been received.</summary>
    public async Task<StepResult> VerifyAssignmentsAsync(string appId, IReadOnlyList<AppAssignment> assignments,
        IProgress<string>? progress, CancellationToken ct)
    {
        StepResult Incomplete(string reason)
        {
            var line = "INCOMPLETE  " + reason;
            progress?.Report(line);
            return new StepResult(false, [line], "Could not verify the full assignment list. Check Intune before retrying.");
        }

        try
        {
            var endpoint = $"{GraphApi.BetaUrl}deviceAppManagement/mobileApps/{Uri.EscapeDataString(appId)}/assignments";
            var next = endpoint;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var remaining = new List<JsonObject>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!visited.Add(next)) return Incomplete("Intune repeated an assignment page.");
                var page = await _graph.GetAsync(next, ct).ConfigureAwait(false);
                if (page["value"] is not JsonArray rows) return Incomplete("Missing assignment list.");
                foreach (var row in rows)
                {
                    if (row is not JsonObject item || item["target"] is not JsonObject || item["intent"] is null)
                        return Incomplete("Invalid assignment in the response.");
                    remaining.Add(item);
                }
                if (page["@odata.nextLink"] is not { } link) break;
                // Only pass the bearer token to this app's assignment endpoint. Keep the opaque query intact.
                if (link is not JsonValue value || !value.TryGetValue<string>(out var url) ||
                    !url.StartsWith(endpoint + "?", StringComparison.OrdinalIgnoreCase) || url.Contains('#'))
                    return Incomplete("Invalid link to the next assignment page.");
                next = url;
            }
            var lines = new List<string>();
            var ok = true;
            foreach (var assignment in assignments)
            {
                var expected = Key(assignment);
                var index = remaining.FindIndex(row => string.Equals(Key(row), expected, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) remaining.RemoveAt(index);
                else ok = false;
                lines.Add((index >= 0 ? "OK      " : "MISSING ") + assignment.Description);
            }
            foreach (var extra in remaining)
            {
                ok = false;
                lines.Add($"UNEXPECTED  {extra["intent"]} · {extra["target"]?["@odata.type"]} {extra["target"]?["groupId"]}".TrimEnd());
            }
            foreach (var line in lines) progress?.Report(line);
            return new StepResult(ok, lines, ok ? null : "The assignments returned by Intune do not match the requested list.");
        }
        catch (GraphException ex)
        {
            return Incomplete($"Intune returned HTTP {(int)ex.Status} while reading assignments.");
        }
        catch (HttpRequestException) { return Incomplete("Network error while reading assignments."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Incomplete("Assignment verification timed out."); }
        catch (System.Text.Json.JsonException) { return Incomplete("Invalid JSON in the assignment response."); }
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
