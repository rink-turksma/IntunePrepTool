using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class AssignmentSettingsTests
{
    private static readonly AppAssignment Full = new()
    {
        Target = AssignmentTargetKind.AllDevices, Foreground = true, DeviceTime = true, AvailableFrom = new(2027, 1, 4, 8, 30, 0), Deadline = new(2027, 1, 11, 17, 0, 0),
        RestartGrace = 1440, RestartCountdown = 15, RestartSnooze = 240
    };

    [Fact]
    public void All_settings_go_to_graph_and_come_back()
    {
        Assert.Empty(Full.Validate());
        var settings = IntuneDirectory.Body(Full)["settings"]!.AsObject();
        Assert.Equal("foreground", settings["deliveryOptimizationPriority"]!.ToString());
        Assert.Equal("""{"@odata.type":"#microsoft.graph.mobileAppInstallTimeSettings","useLocalTime":true,"startDateTime":"2027-01-04T08:30:00Z","deadlineDateTime":"2027-01-11T17:00:00Z"}""", settings["installTimeSettings"]!.ToJsonString());
        Assert.Equal("""{"@odata.type":"#microsoft.graph.win32LobAppRestartSettings","gracePeriodInMinutes":1440,"countdownDisplayBeforeRestartInMinutes":15,"restartNotificationSnoozeDurationInMinutes":240}""", settings["restartSettings"]!.ToJsonString());
        var back = new AppAssignment();
        AssignmentSettings.Read(settings, back);
        Assert.Equal((true, true, Full.AvailableFrom, Full.Deadline, 1440, 15, 240), (back.Foreground, back.DeviceTime, back.AvailableFrom, back.Deadline, back.RestartGrace, back.RestartCountdown, back.RestartSnooze));
        Assert.Equal("Required · All devices · from 2027-01-04 08:30 device time · deadline 2027-01-11 17:00 device time · restart within 1440 min · foreground download", Full.Description);

        var project = new PackageProject { Name = "Demo" };
        project.Apps.Add(new PackageApp { Key = "System-x64", Assignments = { ["T"] = [Full, new() { Target = AssignmentTargetKind.AllUsers }] } });
        var json = PackageProjectSerializer.Serialize(project);
        Assert.Equal(Full.Description, PackageProjectSerializer.Deserialize(json).Apps[0].Assignments["T"][0].Description);
        Assert.Equal(json.IndexOf("restartGrace", StringComparison.OrdinalIgnoreCase), json.LastIndexOf("restartGrace", StringComparison.OrdinalIgnoreCase)); // defaults are not written
    }

    [Fact]
    public void An_unchanged_part_stays_exactly_as_intune_has_it()
    {
        // A time with an offset, and parts that this app does not know.
        var row = JsonNode.Parse("""
            {"intent":"required","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget"},"settings":{"notifications":"showAll","unknown":5,"autoUpdateSettings":{"autoUpdateSupersededApps":"enabled"},
             "installTimeSettings":{"useLocalTime":false,"startDateTime":null,"deadlineDateTime":"2027-01-01T02:00:00.0000000+02:00","new":1},"restartSettings":{"gracePeriodInMinutes":60,"countdownDisplayBeforeRestartInMinutes":10,"restartNotificationSnoozeDurationInMinutes":null}}}
            """)!.AsObject();
        var item = new AppAssignment { Target = AssignmentTargetKind.AllDevices, Source = row, Edited = true };
        AssignmentSettings.Read(row["settings"]!.AsObject(), item);
        Assert.Equal((new DateTime(2027, 1, 1), 60, null), (item.Deadline, item.RestartGrace, item.RestartSnooze));
        item.Notifications = AssignmentNotifications.HideAll;
        var expected = row["settings"]!.DeepClone();
        expected["notifications"] = "hideAll";
        Assert.True(JsonNode.DeepEquals(expected, IntuneDirectory.Body(item)["settings"]));
        item.Deadline = null;
        var sent = IntuneDirectory.Body(item)["settings"]!;
        Assert.Null(sent["installTimeSettings"]);
        Assert.Equal("5", sent["unknown"]!.ToString());
        Assert.NotNull(sent["autoUpdateSettings"]);
        Assert.Equal("60", sent["restartSettings"]!["gracePeriodInMinutes"]!.ToString());
    }

    [Fact]
    public void Combinations_that_intune_does_not_have_are_refused()
    {
        void Wrong(Action<AppAssignment> change)
        {
            var item = Full.Clone();
            change(item);
            Assert.NotEmpty(item.Validate());
        }
        Wrong(a => a.Intent = AssignmentIntent.Available);
        Wrong(a => a.Intent = AssignmentIntent.Uninstall);
        Wrong(a => a.Deadline = a.AvailableFrom);
        Wrong(a => a.RestartGrace = AppAssignment.MaxRestartGrace + 1);
        Wrong(a => a.RestartCountdown = null);
        Wrong(a => a.RestartCountdown = 1441);
        Wrong(a => a.RestartSnooze = 1441);
        foreach (var intent in Enum.GetValues<AssignmentIntent>())
        {
            var item = Full.Clone();
            item.Intent = intent;
            item.FitIntent();
            Assert.Empty(item.Validate());
        }
    }

    [Fact]
    public async Task Settings_that_intune_does_not_keep_are_reported()
    {
        var intune = new FakeIntune { ChangeAssignment = row => row["settings"]!["restartSettings"] = null };
        var result = await new IntuneDirectory(new HttpClient(intune), "token").AssignAsync("app", [Full.Clone(), new() { Target = AssignmentTargetKind.AllUsers }], null, default);
        Assert.False(result.Success);
        Assert.StartsWith("SETTINGS DIFFER", result.Lines[0]);
        Assert.StartsWith("OK", result.Lines[1]);
    }

    [Fact]
    public void Another_variant_keeps_the_source_folder_and_drops_what_belonged_to_the_old_one()
    {
        AppTarget old = new(InstallContext.System, PackageArchitecture.X86), next = new(InstallContext.User, PackageArchitecture.X64);
        var root = Directory.CreateTempSubdirectory("ipt variant ").FullName;
        try
        {
            var project = new PackageProject { Name = "Demo", FilePath = Path.Combine(root, "Demo.iptpkg") };
            project.Apps.Add(new PackageApp { Key = old.Key });
            var exe = (ExeComponent)project.AddComponent(ComponentKind.Exe, old);
            (exe.DetectionKey, exe.DetectionView) = ("Demo_is1", "Registry32");
            var msix = (MsixComponent)project.AddComponent(ComponentKind.Msix, old);
            msix.SelectPackage("a.msixbundle", new MsixMetadata("A", "CN=A", "2.0.0.0", "A_1234567890abc", "x64", true, "1.5.0.0"));
            Assert.Null(msix.MinimumVersion);
            var folder = Building.PackageSources.Prepare(project, old);
            var app = project.Apps[0];
            (app.LastIntuneWin, app.LastBuildUtc, app.LastBuildFingerprint) = ("x", DateTime.UtcNow, "f");
            app.IntuneAppIds["T"] = "id";

            project.ChangeAppTarget(old, next);
            Assert.Equal(folder, project.SourceFolderFor(next)); // extra files stay part of the package
            Assert.Null(exe.DetectionKey ?? exe.DetectionView);
            Assert.Equal("1.5.0.0", msix.MinimumVersion);
            Assert.Null(app.LastIntuneWin ?? app.LastBuildFingerprint);
            Assert.Equal("id", app.IntuneAppIds["T"]); // for supersedence
            // A new app of the old variant does not get the folder that is in use.
            project.AddApp(old);
            Assert.NotEqual(folder, Building.PackageSources.Prepare(project, old));
            Assert.Equal(2, project.Apps.Select(a => a.SourceFolder).Distinct().Count());
        }
        finally { Directory.Delete(root, true); }
    }
}
