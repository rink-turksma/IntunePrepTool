using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class ScheduledTaskTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ipt task ").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static (PackageProject Project, ScheduledTaskComponent Task) Package(PackageContextMode mode, InstallContext context,
        ArchitectureMode architecture = ArchitectureMode.X64)
    {
        var project = new PackageProject { Name = "Tasks", ContextMode = mode, ArchitectureMode = architecture };
        var task = (ScheduledTaskComponent)project.AddComponent(ComponentKind.ScheduledTask, context);
        task.TaskName = "Contoso O'Sync";
        task.Code = "Write-Output 'sync'";
        task.Triggers = ScheduledTaskTrigger.AtLogon | ScheduledTaskTrigger.Weekly;
        task.Time = new TimeOnly(8, 30);
        task.Days = [DayOfWeek.Friday, DayOfWeek.Monday];
        return (project, task);
    }

    private GeneratedApp Build(PackageProject project) =>
        new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), _root);

    [Fact]
    public void A_new_task_lists_what_is_missing()
    {
        var task = new ScheduledTaskComponent { Context = InstallContext.System };
        var messages = task.Validate().Select(i => i.Message).ToList();
        Assert.Contains("Task name is required.", messages);
        Assert.Contains("Enter or import the PowerShell code the task runs.", messages);
        Assert.Contains("Choose at least one trigger.", messages);
    }

    [Theory]
    [InlineData("Sync\\Daily")]
    [InlineData("Sync: daily")]
    public void Task_names_with_reserved_characters_are_rejected(string name)
    {
        var (_, task) = Package(PackageContextMode.System, InstallContext.System);
        task.TaskName = name;
        Assert.Contains(task.Validate(), i => i.Message.StartsWith("The task name cannot contain"));
    }

    [Fact]
    public void At_startup_requires_system_and_weekly_requires_days_and_time()
    {
        var (_, task) = Package(PackageContextMode.System, InstallContext.System);
        task.RunAs = ScheduledTaskRunAs.SignedInUsers;
        task.Triggers = ScheduledTaskTrigger.AtStartup | ScheduledTaskTrigger.Weekly;
        task.Days.Clear();
        task.Time = null;
        var messages = task.Validate().Select(i => i.Message).ToList();
        Assert.Contains(messages, m => m.StartsWith("'At startup' needs a task that runs as SYSTEM"));
        Assert.Contains("A weekly trigger needs at least one day.", messages);
        Assert.Contains("A daily or weekly trigger needs a time.", messages);
    }

    [Fact]
    public void System_task_runs_as_system_from_a_protected_folder()
    {
        var (project, _) = Package(PackageContextMode.System, InstallContext.System);
        var app = Build(project);
        var install = File.ReadAllText(app.InstallScript);

        Assert.Contains("$taskName = 'Contoso O''Sync'", install);
        Assert.Contains(@"$taskPath = '\IntunePrepTool\'", install);
        Assert.Contains("SetAccessRuleProtection($true, $false)", install);
        Assert.Contains("'S-1-5-32-545', 'ReadAndExecute'", install);
        Assert.Contains("-UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest", install);
        Assert.Contains("New-ScheduledTaskTrigger -AtLogOn", install);
        Assert.Contains("-Weekly -DaysOfWeek Monday, Friday -At $at", install);
        Assert.Contains("AddHours(8).AddMinutes(30)", install);
        Assert.Contains("Register-ScheduledTask @register", install);
        Assert.Equal("Write-Output 'sync'", File.ReadAllText(Path.Combine(app.SourceFolder, ScheduledTaskScriptWriter.ScriptFileName(project.Components[0]))));

        Assert.Contains("Unregister-ScheduledTask -TaskName $taskName -TaskPath $taskPath -Confirm:$false", File.ReadAllText(app.UninstallScript));
        Assert.Contains("Get-ScheduledTask -TaskName $taskName -TaskPath $taskPath", File.ReadAllText(app.DetectionScript));
    }

    [Fact]
    public void System_task_can_run_for_every_signed_in_user()
    {
        var (project, task) = Package(PackageContextMode.System, InstallContext.System);
        task.RunAs = ScheduledTaskRunAs.SignedInUsers;
        task.RunAfterInstall = true;
        var install = File.ReadAllText(Build(project).InstallScript);
        Assert.Contains("-GroupId 'S-1-5-32-545' -RunLevel Limited", install);
        Assert.Contains("Start-ScheduledTask", install);
    }

    [Fact]
    public void User_task_belongs_to_the_installing_user()
    {
        var (project, _) = Package(PackageContextMode.User, InstallContext.User);
        var app = Build(project);
        var install = File.ReadAllText(app.InstallScript);

        Assert.Contains("$taskUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name", install);
        Assert.Contains(@"$taskPath = '\'", install);
        Assert.Contains("LOCALAPPDATA", install);
        Assert.DoesNotContain("SetAccessRuleProtection", install);
        Assert.Contains("-AtLogOn -User $taskUser", install);
        Assert.Contains("-UserId $taskUser -LogonType Interactive -RunLevel Limited", install);
        Assert.Contains("$taskUser", File.ReadAllText(app.DetectionScript));
    }

    [Fact]
    public void Program_action_and_32_bit_engine()
    {
        var (project, task) = Package(PackageContextMode.System, InstallContext.System, ArchitectureMode.X86);
        var install = File.ReadAllText(Build(project).InstallScript);
        Assert.Contains("SysWOW64\\WindowsPowerShell", install);

        task.ActionKind = ScheduledTaskActionKind.Program;
        task.ProgramPath = @"%ProgramFiles%\Contoso\sync.exe";
        task.ProgramArguments = "/quiet";
        var program = File.ReadAllText(new ScriptGenerator().Generate(project, project.GetWin32Apps().Single(), Path.Combine(_root, "2")).InstallScript);
        Assert.Contains(@"New-ScheduledTaskAction -Execute '%ProgramFiles%\Contoso\sync.exe' -Argument '/quiet'", program);
    }

    [Fact]
    public void Task_settings_survive_save_and_load()
    {
        var (project, task) = Package(PackageContextMode.System, InstallContext.System);
        task.RunAs = ScheduledTaskRunAs.SignedInUsers;
        task.TimeLimitMinutes = 0;
        var copy = (ScheduledTaskComponent)PackageProjectSerializer.Deserialize(PackageProjectSerializer.Serialize(project)).Components.Single();
        Assert.Equal((task.TaskName, task.Code, task.Triggers, task.Time, task.RunAs, 0), (copy.TaskName, copy.Code, copy.Triggers, copy.Time, copy.RunAs, copy.TimeLimitMinutes));
        Assert.Equal([DayOfWeek.Friday, DayOfWeek.Monday], copy.Days);
        Assert.Equal("Task: Contoso O'Sync", copy.Title);
    }
}
