using IntunePrepTool.Core.Prerequisites;

namespace IntunePrepTool.Core.Tests;

public class WindowsSandboxPrerequisiteTests
{
    private static readonly SandboxFacts Suitable = new()
    {
        Edition = "Professional", Build = 26100, InstallationType = "Client", Architecture = 9, Cores = 8,
        MemoryGb = 31.7, FreeDiskGb = 120, Virtualization = true, Feature = 2
    };

    private static PrerequisiteContext Context() => new()
    {
        Http = new HttpClient(), ToolsFolder = Path.Combine(Path.GetTempPath(), "O'Brien tools"), Modules = new PowerShellModuleScanner([])
    };

    [Fact]
    public void Suitable_pc_can_install_and_only_then_gets_a_step()
    {
        var item = new WindowsSandboxPrerequisite();
        Assert.Equal(PrerequisiteLevel.Optional, item.Info.Level);
        var status = WindowsSandboxPrerequisite.Evaluate(Suitable);
        Assert.Equal(PrerequisiteState.Missing, status.State);
        Assert.True(status.NeedsAction);
        var step = Assert.IsType<PowerShellInstallStep>(item.CreateInstallStep(status, Context()));
        Assert.True(step.RequiresAdmin);
        Assert.Contains("-FeatureName 'Containers-DisposableClientVM' -All -NoRestart", step.Script);
        Assert.Contains("O''Brien tools", step.Script);

        foreach (var other in new[] { Suitable with { Edition = "Core" }, Suitable with { Feature = 1, Program = true }, Suitable with { RestartPending = true } })
            Assert.Null(item.CreateInstallStep(WindowsSandboxPrerequisite.Evaluate(other), Context()));
    }

    public static TheoryData<SandboxFacts, string> Unsuitable => new()
    {
        { Suitable with { Edition = "Core" }, "Home" },
        { Suitable with { Edition = "CoreSingleLanguage" }, "Home" },
        { Suitable with { Edition = "ServerStandard", InstallationType = "Server" }, "Windows Server" },
        { Suitable with { Architecture = 0 }, "64-bit" },
        { Suitable with { Build = 17763 }, "1903" },
        { Suitable with { Architecture = 12, Build = 22000 }, "22H2" },
        { Suitable with { Virtualization = false }, "BIOS" },
        { Suitable with { MemoryGb = 2 }, "4 GB" },
        { Suitable with { Cores = 1 }, "2 processor cores" },
        { Suitable with { Feature = null }, "does not offer" },
        { Suitable with { FreeDiskGb = 0.4 }, "1 GB free" },
        { Suitable with { Feature = 1, Program = true, Virtualization = false }, "BIOS" },
    };

    [Theory, MemberData(nameof(Unsuitable))]
    public void Unsuitable_pc_gets_the_reason_and_no_install_button(SandboxFacts facts, string reason)
    {
        var status = WindowsSandboxPrerequisite.Evaluate(facts);
        Assert.Equal(PrerequisiteState.NotSupported, status.State);
        Assert.Contains(reason, status.Detail);
        Assert.False(status.NeedsAction);
        Assert.False(status.IsInstalled);
    }

    [Fact]
    public void Restart_is_asked_until_windows_started_again()
    {
        Assert.Equal(PrerequisiteState.RestartRequired, WindowsSandboxPrerequisite.Evaluate(Suitable with { Feature = 1 }).State);
        Assert.Equal(PrerequisiteState.RestartRequired, WindowsSandboxPrerequisite.Evaluate(Suitable with { Feature = 1, Program = true, RestartPending = true }).State);
        Assert.Equal(PrerequisiteState.Installed, WindowsSandboxPrerequisite.Evaluate(Suitable with { Feature = 1, Program = true }).State);

        var marker = Path.GetTempFileName();
        try
        {
            File.WriteAllText(marker, "2026-12-24T18:00:00.0000000Z");
            Assert.True(WindowsSandboxPrerequisite.RestartPending(marker, new DateTime(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc)));
            Assert.False(WindowsSandboxPrerequisite.RestartPending(marker, new DateTime(2026, 12, 24, 18, 5, 0, DateTimeKind.Utc)));
            File.WriteAllText(marker, "?");
            Assert.False(WindowsSandboxPrerequisite.RestartPending(marker, DateTime.UtcNow));
        }
        finally { File.Delete(marker); }
    }

    [Fact]
    public async Task Reads_the_answer_of_windows_and_reports_an_unreadable_one()
    {
        var facts = WindowsSandboxPrerequisite.Parse("""{"Edition":"Enterprise","Build":26200,"InstallationType":"Client","Architecture":9,"Cores":14,"MemoryGb":31.5,"FreeDiskGb":200.1,"Virtualization":true,"Feature":null}""");
        Assert.NotNull(facts);
        Assert.Null(facts.Feature);
        Assert.Equal(14, facts.Cores);
        Assert.Null(WindowsSandboxPrerequisite.Parse("Access denied"));
        Assert.Equal(PrerequisiteState.Error, (await new WindowsSandboxPrerequisite((_, _) => Task.FromResult<SandboxFacts?>(null)).CheckAsync(Context(), default)).State);
    }

    [Fact]
    public async Task Reads_this_windows_without_administrator_rights()
    {
        if (!OperatingSystem.IsWindows()) return;
        var status = await new WindowsSandboxPrerequisite().CheckAsync(Context(), default);
        Assert.NotEqual(PrerequisiteState.Error, status.State);
    }
}
