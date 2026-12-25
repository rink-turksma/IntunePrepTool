using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace IntunePrepTool.Core.Packaging;

public enum AssignmentIntent
{
    Required,
    Available,
    Uninstall
}

/// <summary>What the assignment targets. Entra groups are chosen as device or user group (Entra itself does not say).</summary>
public enum AssignmentTargetKind
{
    DeviceGroup,
    UserGroup,
    AllDevices,
    AllUsers
}

public enum AssignmentFilterMode
{
    Include,
    Exclude
}

public enum AssignmentNotifications
{
    ShowAll,
    ShowReboot,
    HideAll
}

/// <summary>
/// One Intune assignment of a Win32 app, saved per tenant in the package so the next upload assigns the same way.
/// Device targets can use an Intune assignment filter (device filter).
/// </summary>
public sealed class AppAssignment
{
    public AssignmentIntent Intent { get; set; } = AssignmentIntent.Required;
    public AssignmentTargetKind Target { get; set; } = AssignmentTargetKind.DeviceGroup;

    /// <summary>Entra group (object ID and name for display) for group targets.</summary>
    public string? GroupId { get; set; }

    public string? GroupName { get; set; }

    /// <summary>Exclude this group instead of including it (groups only; no filter possible).</summary>
    public bool Exclude { get; set; }

    public string? FilterId { get; set; }
    public string? FilterName { get; set; }
    public AssignmentFilterMode FilterMode { get; set; } = AssignmentFilterMode.Include;
    public AssignmentNotifications Notifications { get; set; } = AssignmentNotifications.ShowAll;

    /// <summary>The assignment as Intune returned it. Not saved in the package.</summary>
    [JsonIgnore]
    public JsonObject? Source { get; set; }

    /// <summary>Changed after it was read from Intune. Unchanged ones go back exactly as they came, with every setting.</summary>
    [JsonIgnore]
    public bool Edited { get; set; }

    private bool AsInIntune => Source is not null && !Edited;

    public bool IsGroup => Target is AssignmentTargetKind.DeviceGroup or AssignmentTargetKind.UserGroup;
    public bool IsDeviceTarget => Target is AssignmentTargetKind.DeviceGroup or AssignmentTargetKind.AllDevices;

    /// <summary>Device filters are offered for device targets that are included. A filter that Intune already has on users can stay.</summary>
    public bool CanUseFilter => (IsDeviceTarget || HasIntuneFilter) && !Exclude;

    [JsonIgnore]
    public bool HasIntuneFilter => Source?["target"]?["deviceAndAppManagementAssignmentFilterId"]?.ToString() is { Length: > 0 } id && id != Guid.Empty.ToString();

    /// <summary>A target that this app does not know, for example a Configuration Manager collection. It can stay or be removed.</summary>
    [JsonIgnore]
    public bool IsUnknownTarget => AsInIntune && IsGroup && GroupId is null;

    public IEnumerable<string> Validate()
    {
        if (AsInIntune) yield break;
        if (IsGroup && string.IsNullOrWhiteSpace(GroupId)) yield return "Choose an Entra group.";
        if (Exclude && !IsGroup) yield return "Only groups can be excluded.";
        if (FilterId is not null && !CanUseFilter) yield return "A device filter can only be used with an included device group or all devices.";
    }

    public string TargetText => Target switch
    {
        AssignmentTargetKind.AllDevices => "All devices",
        AssignmentTargetKind.AllUsers => "All users",
        _ when IsUnknownTarget => "Other target: " + (Source!["target"]?["@odata.type"]?.ToString() ?? "unknown").Replace("#microsoft.graph.", string.Empty, StringComparison.Ordinal),
        _ when AsInIntune && IsGroup => $"Group: {GroupName ?? GroupId}", // Intune does not tell devices from users
        AssignmentTargetKind.DeviceGroup => $"Device group: {GroupName ?? GroupId}",
        _ => $"User group: {GroupName ?? GroupId}"
    };

    public string Description =>
        $"{(Exclude ? "Exclude" : AsInIntune ? IntuneIntent : Intent.ToString())} · {TargetText}" +
        (FilterId is null ? string.Empty : $" · filter {(FilterMode == AssignmentFilterMode.Include ? "include" : "exclude")}: {FilterName ?? FilterId}");

    private string IntuneIntent => Source!["intent"]?.ToString() is { Length: > 0 } text ? char.ToUpperInvariant(text[0]) + text[1..] : Intent.ToString();

    public AppAssignment Clone() => (AppAssignment)MemberwiseClone();
}
