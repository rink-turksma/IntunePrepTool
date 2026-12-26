using System.Text.Json.Nodes;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.Core.Tests;

public sealed class AssignmentProposalTests
{
    private readonly FakeIntune _intune = new();
    private readonly IntuneDirectory _directory;
    public AssignmentProposalTests() => _directory = new IntuneDirectory(new HttpClient(_intune), "token");

    private const string Deadline = """{"@odata.type":"#microsoft.graph.win32LobAppAssignmentSettings","notifications":"hideAll","installTimeSettings":{"deadlineDateTime":"2027-01-01T00:00:00Z"}}""";

    /// <summary>All devices required with a filter and a deadline, and a group (SG-Win-Devices) with available.</summary>
    private void InIntune() => _intune.Assignments["app"] = JsonNode.Parse($$"""
        [{"intent":"required","target":{"@odata.type":"#microsoft.graph.allDevicesAssignmentTarget","deviceAndAppManagementAssignmentFilterId":"f1","deviceAndAppManagementAssignmentFilterType":"include"},"settings":{{Deadline}}},
         {"intent":"available","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"g1"},"settings":{{Deadline}}}]
        """)!.AsArray();

    private async Task<(IReadOnlyList<AppAssignment> Loaded, IReadOnlyList<AppAssignment> Wanted, IReadOnlyList<string> Problems)> Apply(params AssignmentChange[] changes)
    {
        var filters = await _directory.ListWindowsFiltersAsync(default);
        var loaded = await _directory.ReadAssignmentsAsync("app", filters, default);
        var (wanted, problems) = await AssignmentProposal.ApplyAsync(loaded, changes, _directory, filters, default);
        Assert.All(_intune.Requests, r => Assert.Equal(HttpMethod.Get, r.Method)); // a proposal never writes
        return (loaded, wanted, problems);
    }

    private static AssignmentChange Set(AssignmentTargetKind target, AssignmentIntent intent, string? group = null, string? filter = null, bool exclude = false) => new(false, target, exclude, group, intent, filter);
    private static AssignmentChange Remove(AssignmentTargetKind target, string? group = null) => new(true, target, false, group, AssignmentIntent.Required);

    [Fact]
    public async Task Only_the_named_targets_change_and_hidden_settings_stay()
    {
        InIntune();
        var (loaded, wanted, problems) = await Apply(Set(AssignmentTargetKind.DeviceGroup, AssignmentIntent.Required, "sg-win-devices"), Set(AssignmentTargetKind.UserGroup, AssignmentIntent.Available, "SG-Win-Users"));
        Assert.Empty(problems);
        var lines = AssignmentProposal.Differences(loaded, wanted);
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l.StartsWith("Add:") && l.Contains("User group: SG-Win-Users"));
        Assert.Contains(lines, l => l.StartsWith("Change:") && l.Contains("Available") && l.EndsWith("Required · Device group: SG-Win-Devices · deadline 2027-01-01 00:00 UTC"));

        var result = await _directory.SaveAssignmentsAsync("app", loaded, wanted, null, default);
        Assert.True(result.Success, result.Error);
        var rows = _intune.Assignments["app"].Select(r => r!.AsObject()).ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal("f1", rows[0]["target"]!["deviceAndAppManagementAssignmentFilterId"]!.ToString()); // not mentioned: as it was
        Assert.Equal(("required", "g1"), (rows[1]["intent"]!.ToString(), rows[1]["target"]!["groupId"]!.ToString()));
        Assert.All(rows.Take(2), r => Assert.Equal(("hideAll", "2027-01-01T00:00:00Z"), (r["settings"]!["notifications"]!.ToString(), r["settings"]!["installTimeSettings"]!["deadlineDateTime"]!.ToString())));
    }

    [Fact]
    public async Task What_intune_has_already_is_no_change_and_a_filter_is_kept_changed_or_removed()
    {
        InIntune();
        var (loaded, wanted, _) = await Apply(Set(AssignmentTargetKind.AllDevices, AssignmentIntent.Required), Set(AssignmentTargetKind.DeviceGroup, AssignmentIntent.Available, "SG-Win-Devices"));
        Assert.Empty(AssignmentProposal.Differences(loaded, wanted));
        (_, wanted, _) = await Apply(Set(AssignmentTargetKind.AllDevices, AssignmentIntent.Uninstall));
        Assert.Equal("f1", wanted[0].FilterId);
        (_, wanted, _) = await Apply(Set(AssignmentTargetKind.AllDevices, AssignmentIntent.Required, filter: ""));
        Assert.True(wanted[0].Edited);
        Assert.Null(wanted[0].FilterId);
        (_, wanted, var problems) = await Apply(Set(AssignmentTargetKind.DeviceGroup, AssignmentIntent.Required, "SG-Win-Devices", "win11"));
        Assert.Empty(problems);
        Assert.Equal("f1", wanted[1].FilterId);
    }

    [Fact]
    public async Task A_deadline_goes_when_the_new_intent_has_none()
    {
        InIntune();
        var (loaded, wanted, problems) = await Apply(Set(AssignmentTargetKind.AllDevices, AssignmentIntent.Available));
        Assert.Empty(problems);
        Assert.Null(wanted[0].Deadline);
        Assert.True((await _directory.SaveAssignmentsAsync("app", loaded, wanted, null, default)).Success);
        Assert.Null(_intune.Assignments["app"][0]!["settings"]!["installTimeSettings"]);
    }

    [Fact]
    public async Task Removing_and_excluding_a_group()
    {
        InIntune();
        var (loaded, wanted, problems) = await Apply(Remove(AssignmentTargetKind.AllDevices), Set(AssignmentTargetKind.DeviceGroup, AssignmentIntent.Required, "SG-Win-Devices", exclude: true));
        Assert.Empty(problems);
        var only = Assert.Single(wanted);
        Assert.True(only.Exclude);
        Assert.Null(only.Source); // another kind of target
        Assert.Equal(["Add:", "Remov", "Remov"], AssignmentProposal.Differences(loaded, wanted).Select(l => l[..Math.Min(l.StartsWith('A') ? 4 : 5, l.Length)]).Order());
    }

    [Fact]
    public async Task What_cannot_be_done_is_a_problem_and_never_a_guess()
    {
        InIntune();
        var (loaded, wanted, problems) = await Apply(Set(AssignmentTargetKind.DeviceGroup, AssignmentIntent.Required, "SG-Win"), Set(AssignmentTargetKind.AllDevices, AssignmentIntent.Required, filter: "iOS"), Remove(AssignmentTargetKind.AllUsers));
        Assert.Equal(3, problems.Count);
        Assert.Contains("no group named SG-Win", problems[0]); // the start of a name is not enough
        Assert.Contains("filter named iOS", problems[1]);
        Assert.Contains("All users", problems[2]);
        Assert.Empty(AssignmentProposal.Differences(loaded, wanted));
    }
}
