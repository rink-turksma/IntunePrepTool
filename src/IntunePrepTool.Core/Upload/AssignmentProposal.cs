using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Upload;

/// <summary>
/// One change that an AI client asks for, with names instead of IDs. Set adds the target or changes what it has; Remove takes
/// every assignment of the target away. Everything that is not mentioned stays.
/// </summary>
/// <param name="Filter">Name of a device filter. Null keeps the current one, an empty text removes it.</param>
public sealed record AssignmentChange(bool Remove, AssignmentTargetKind Target, bool Exclude, string? Group, AssignmentIntent Intent,
    string? Filter = null, AssignmentFilterMode FilterMode = AssignmentFilterMode.Include);

/// <summary>
/// Changed assignments of an app that is in Intune already, as an AI client asks for them. It approves nothing: IntunePrepTool
/// compares it with what Intune has and shows the differences, and only the user can save them there.
/// </summary>
public sealed record AssignmentRequest(string Tenant, string AppId, string AppName, IReadOnlyList<AssignmentChange> Changes)
{
    /// <summary>Starts IntunePrepTool.exe with a request file.</summary>
    public const string Option = "--assignment-request";
}

/// <param name="Changes">What was saved, when it is exactly what the client asked for. Otherwise only <paramref name="Edited"/>.</param>
public sealed record AssignmentOutcome(string State, IReadOnlyList<string>? Changes = null, bool Edited = false)
{
    /// <summary>Saved, and read back from Intune.</summary>
    public const string Saved = "saved";

    /// <summary>Sent to Intune, but not everything is confirmed.</summary>
    public const string Unconfirmed = "unconfirmed";

    /// <summary>Intune has what was asked for already.</summary>
    public const string Same = "nothingToChange";

    /// <summary>The window was closed and nothing was changed.</summary>
    public const string NotSaved = "notSaved";

    /// <summary>There is already a window for this app.</summary>
    public const string AlreadyOpen = "alreadyOpen";
}

public static class AssignmentProposal
{
    /// <summary>
    /// The list that Intune would get. A problem is something that cannot be carried out as asked; the rest of the list is still
    /// useful for the user to look at.
    /// </summary>
    public static async Task<(IReadOnlyList<AppAssignment> Wanted, IReadOnlyList<string> Problems)> ApplyAsync(IReadOnlyList<AppAssignment> loaded,
        IReadOnlyList<AssignmentChange> changes, IntuneDirectory directory, IReadOnlyList<AssignmentFilter> filters, CancellationToken ct)
    {
        var wanted = loaded.Select(a => a.Clone()).ToList();
        var problems = new List<string>();
        foreach (var change in changes)
        {
            EntraGroup? group = null;
            var grouped = change.Target is AssignmentTargetKind.DeviceGroup or AssignmentTargetKind.UserGroup;
            if (grouped)
            {
                var name = change.Group?.Trim() ?? "";
                // A group that has the app already can be meant, also when another group has the same name.
                var current = loaded.Where(a => a.IsGroup && a.GroupId is not null && string.Equals(a.GroupName, name, StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.GroupId!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var found = (await directory.SearchGroupsAsync(name, ct).ConfigureAwait(false)).Where(g => g.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (change.Remove && current.Count == 1) group = found.FirstOrDefault(g => g.Id == current[0]) ?? new EntraGroup(current[0], name, null, false, true, false);
                else if (found.Count == 1) group = found[0];
                else
                {
                    problems.Add(found.Count == 0 ? $"There is no group named {name}." : $"{found.Count} groups are named {name}. Choose the right one with Edit.");
                    continue;
                }
            }
            bool Same(AppAssignment a) => grouped ? a.IsGroup && a.GroupId is { } id && id.Equals(group!.Id, StringComparison.OrdinalIgnoreCase) : a.Target == change.Target;
            if (change.Remove)
            {
                if (wanted.RemoveAll(Same) == 0) problems.Add($"{Name(change)} has no assignment to remove.");
                continue;
            }
            AssignmentFilter? filter = null;
            if (!string.IsNullOrWhiteSpace(change.Filter))
            {
                filter = filters.FirstOrDefault(f => f.DisplayName.Equals(change.Filter.Trim(), StringComparison.OrdinalIgnoreCase));
                if (filter is null)
                {
                    problems.Add($"There is no Windows device filter named {change.Filter.Trim()}.");
                    continue;
                }
            }
            var existing = wanted.Where(Same).ToList();
            if (existing.Count > 1)
            {
                problems.Add($"{Name(change)} has several assignments. Change them with Edit.");
                continue;
            }
            // Including a group that is excluded now, or the other way round, is another kind of target in Intune.
            var item = existing.Count == 1 && existing[0].Exclude == change.Exclude ? existing[0].Clone() : new AppAssignment
            {
                Target = change.Target, GroupId = group?.Id, GroupName = group?.DisplayName, Exclude = change.Exclude
            };
            var before = (item.Intent, item.FilterId, item.FilterMode);
            item.Intent = change.Intent;
            if (filter is not null) (item.FilterId, item.FilterName, item.FilterMode) = (filter.Id, filter.DisplayName, change.FilterMode);
            else if (change.Filter is not null) item.FilterId = item.FilterName = null;
            if (item.Source is not null)
            {
                if (before == (item.Intent, item.FilterId, item.FilterMode)) continue; // Intune has it already
                item.Edited = true;
                item.FitIntent();
                if (grouped) item.Target = change.Target;
            }
            if (item.Validate().FirstOrDefault() is { } invalid)
            {
                problems.Add($"{Name(change)}: {invalid}");
                continue;
            }
            if (existing.Count == 1) wanted[wanted.IndexOf(existing[0])] = item;
            else wanted.Add(item);
        }
        return (wanted, problems);
    }

    private static string Name(AssignmentChange change) => change.Target switch
    {
        AssignmentTargetKind.AllDevices => "All devices", AssignmentTargetKind.AllUsers => "All users", _ => change.Group?.Trim() ?? "The group"
    };

    /// <summary>The differences for the user, one line each.</summary>
    public static IReadOnlyList<string> Differences(IReadOnlyList<AppAssignment> loaded, IReadOnlyList<AppAssignment> wanted) =>
    [
        .. wanted.Where(a => a.Source is null).Select(a => "Add:  " + a.Description),
        .. wanted.Where(a => a.Edited).Select(a => $"Change:  {loaded.FirstOrDefault(l => ReferenceEquals(l.Source, a.Source))?.Description}  →  {a.Description}"),
        .. loaded.Where(a => !wanted.Any(w => ReferenceEquals(w.Source, a.Source))).Select(a => "Remove:  " + a.Description)
    ];
}
