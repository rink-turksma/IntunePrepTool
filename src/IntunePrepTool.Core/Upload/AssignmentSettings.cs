using System.Globalization;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Upload;

/// <summary>
/// The settings of an assignment in Microsoft Graph (win32LobAppAssignmentSettings). A part is only written when it really
/// changed, so everything that this app does not know stays as it is in Intune.
/// </summary>
internal static class AssignmentSettings
{
    private sealed record Times(bool DeviceTime, DateTime? From, DateTime? Deadline);
    private sealed record Restart(int? Grace, int? Countdown, int? Snooze);

    public static void Read(JsonObject? settings, AppAssignment into)
    {
        into.Notifications = settings?["notifications"]?.ToString() switch
        {
            "showReboot" => AssignmentNotifications.ShowReboot, "hideAll" => AssignmentNotifications.HideAll, _ => AssignmentNotifications.ShowAll
        };
        into.Foreground = settings?["deliveryOptimizationPriority"]?.ToString() == "foreground";
        (into.DeviceTime, into.AvailableFrom, into.Deadline) = TimesOf(settings);
        (into.RestartGrace, into.RestartCountdown, into.RestartSnooze) = RestartOf(settings);
    }

    private static Times TimesOf(JsonObject? settings)
    {
        var times = settings?["installTimeSettings"] as JsonObject;
        var (from, deadline) = (Clock(times?["startDateTime"]), Clock(times?["deadlineDateTime"]));
        return new((from ?? deadline) is not null && times?["useLocalTime"]?.ToString() == "true", from, deadline);
    }

    private static Restart RestartOf(JsonObject? settings)
    {
        var restart = settings?["restartSettings"] as JsonObject;
        int? Number(string name) => int.TryParse(restart?[name]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        return Number("gracePeriodInMinutes") is { } grace
            ? new(grace, Number("countdownDisplayBeforeRestartInMinutes"), Number("restartNotificationSnoozeDurationInMinutes")) : new(null, null, null);
    }

    /// <summary>Graph writes the clock time as if it were UTC, also when the time of the device counts.</summary>
    private static DateTime? Clock(JsonNode? value) =>
        DateTimeOffset.TryParse(value?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? DateTime.SpecifyKind(time.UtcDateTime, DateTimeKind.Unspecified) : null;

    private static string? Text(DateTime? clock) => clock?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static JsonObject Write(JsonObject? current, AppAssignment assignment)
    {
        var settings = current?.DeepClone() as JsonObject ?? new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.win32LobAppAssignmentSettings",
            ["deliveryOptimizationPriority"] = "notConfigured",
            ["installTimeSettings"] = null,
            ["restartSettings"] = null
        };
        settings["notifications"] = assignment.Notifications switch
        {
            AssignmentNotifications.ShowReboot => "showReboot",
            AssignmentNotifications.HideAll => "hideAll",
            _ => "showAll"
        };
        if (settings["deliveryOptimizationPriority"]?.ToString() == "foreground" != assignment.Foreground)
            settings["deliveryOptimizationPriority"] = assignment.Foreground ? "foreground" : "notConfigured";
        if (TimesOf(settings) != new Times(assignment.DeviceTime, assignment.AvailableFrom, assignment.Deadline))
            settings["installTimeSettings"] = (assignment.AvailableFrom ?? assignment.Deadline) is null ? null : new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppInstallTimeSettings", ["useLocalTime"] = assignment.DeviceTime,
                ["startDateTime"] = Text(assignment.AvailableFrom), ["deadlineDateTime"] = Text(assignment.Deadline)
            };
        if (RestartOf(settings) != new Restart(assignment.RestartGrace, assignment.RestartCountdown, assignment.RestartSnooze))
            settings["restartSettings"] = assignment.RestartGrace is null ? null : new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppRestartSettings", ["gracePeriodInMinutes"] = assignment.RestartGrace,
                ["countdownDisplayBeforeRestartInMinutes"] = assignment.RestartCountdown, ["restartNotificationSnoozeDurationInMinutes"] = assignment.RestartSnooze
            };
        return settings;
    }

    /// <summary>Whether Intune kept the settings that this app sets.</summary>
    public static bool Kept(JsonObject row, AppAssignment assignment)
    {
        var settings = row["settings"] as JsonObject;
        return settings?["deliveryOptimizationPriority"]?.ToString() == "foreground" == assignment.Foreground &&
               TimesOf(settings) == new Times(assignment.DeviceTime, assignment.AvailableFrom, assignment.Deadline) &&
               RestartOf(settings) == new Restart(assignment.RestartGrace, assignment.RestartCountdown, assignment.RestartSnooze);
    }
}
