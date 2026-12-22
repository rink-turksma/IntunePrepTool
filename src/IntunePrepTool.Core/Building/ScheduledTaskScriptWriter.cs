using System.Text;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Core.Building;

/// <summary>
/// Creates, removes and detects a scheduled task with the ScheduledTasks PowerShell module.
///
/// System app: task in the \IntunePrepTool\ folder, runs as SYSTEM or as every signed-in user (Users group,
/// limited, as in 1.x). The PowerShell code is installed in %ProgramData%\IntunePrepTool\ScheduledTasks, a folder
/// with its own ACL (SYSTEM and Administrators full control, Users read and execute), so a standard user cannot
/// change a script that runs as SYSTEM.
///
/// User app: task in the root folder for the installing user only. The user name is part of the task name,
/// because task names are machine-wide. The code lives in %LOCALAPPDATA%\IntunePrepTool\ScheduledTasks.
/// </summary>
internal sealed class ScheduledTaskScriptWriter : IComponentScriptWriter
{
    public ComponentKind Kind => ComponentKind.ScheduledTask;

    public IEnumerable<string> GetSourceFiles(PackageComponent component) => [];

    public static string ScriptFileName(PackageComponent component) => $"task-{component.Id:N}.ps1";

    private static string Quote(string text) => "'" + System.Text.RegularExpressions.Regex.Replace(
        text, "['\u2018\u2019\u201A\u201B]", "$0$0") + "'";

    /// <summary>$taskName, $taskPath, $taskFolder and $scriptFile, computed the same way in every script.</summary>
    private static void WriteNames(ScriptBuilder script, ScheduledTaskComponent task)
    {
        var name = task.TaskName.Trim();
        if (task.IsSystem)
        {
            script.Line($"$taskName = {Quote(name)}")
                .Line($"$taskPath = {Quote(ScheduledTaskComponent.TaskFolder)}")
                .Line("$taskFolder = Join-Path $env:ProgramData 'IntunePrepTool\\ScheduledTasks'");
        }
        else
        {
            script.Line("$taskUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name")
                .Line($"$taskName = {Quote(name + " (")} + ($taskUser -split '\\\\')[-1] + ')'")
                .Line("$taskPath = '\\'")
                .Line("$taskFolder = Join-Path $env:LOCALAPPDATA 'IntunePrepTool\\ScheduledTasks'");
        }
        script.Line($"$scriptFile = Join-Path $taskFolder {Quote(ScriptFileName(task))}");
    }

    public void WriteInstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var task = (ScheduledTaskComponent)component;
        script.Line().Line($"Write-Output {Quote($"Scheduled task install: {task.Title}")}");
        WriteNames(script, task);

        if (task.ActionKind == ScheduledTaskActionKind.PowerShellScript)
        {
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(task.Code)).ToArray();
            script.AddActionFile(ScriptFileName(task), bytes);
            script.Line("[void][IO.Directory]::CreateDirectory($taskFolder)");
            if (task.IsSystem) WriteProtectedFolder(script);
            // Delete first: a new file is owned by the installer, not by whoever created an old one.
            script.Line("if ([IO.File]::Exists($scriptFile)) { [IO.File]::Delete($scriptFile) }")
                .Line($"Copy-Item -LiteralPath (Join-Path $PSScriptRoot {Quote(ScriptFileName(task))}) -Destination $scriptFile")
                .Line("$engine = Join-Path $env:SystemRoot 'System32\\WindowsPowerShell\\v1.0\\powershell.exe'");
            if (task.Architecture == PackageArchitecture.X86)
                script.Line("if ([Environment]::Is64BitOperatingSystem) { $engine = Join-Path $env:SystemRoot 'SysWOW64\\WindowsPowerShell\\v1.0\\powershell.exe' }");
            script.Line("$action = New-ScheduledTaskAction -Execute $engine -Argument ('-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"' + $scriptFile + '\"')");
        }
        else
        {
            var arguments = task.ProgramArguments.Trim();
            script.Line($"$action = New-ScheduledTaskAction -Execute {Quote(task.ProgramPath.Trim())}" +
                        (arguments.Length > 0 ? $" -Argument {Quote(arguments)}" : string.Empty));
        }

        script.Line("$triggers = @()");
        if (task.Triggers.HasFlag(ScheduledTaskTrigger.AtLogon))
            script.Line(task.IsSystem
                ? "$triggers += New-ScheduledTaskTrigger -AtLogOn"
                : "$triggers += New-ScheduledTaskTrigger -AtLogOn -User $taskUser");
        if (task.Triggers.HasFlag(ScheduledTaskTrigger.AtStartup))
            script.Line("$triggers += New-ScheduledTaskTrigger -AtStartup -RandomDelay (New-TimeSpan -Seconds 30)");
        if (task.Time is { } time && (task.Triggers.HasFlag(ScheduledTaskTrigger.Daily) || task.Triggers.HasFlag(ScheduledTaskTrigger.Weekly)))
            script.Line($"$at = [datetime]::Today.AddHours({time.Hour}).AddMinutes({time.Minute})");
        if (task.Triggers.HasFlag(ScheduledTaskTrigger.Daily))
            script.Line("$triggers += New-ScheduledTaskTrigger -Daily -At $at");
        if (task.Triggers.HasFlag(ScheduledTaskTrigger.Weekly))
            script.Line($"$triggers += New-ScheduledTaskTrigger -Weekly -DaysOfWeek {string.Join(", ", task.Days.Distinct().OrderBy(d => ((int)d + 6) % 7))} -At $at");

        if (!task.IsSystem)
            script.Line("$principal = New-ScheduledTaskPrincipal -UserId $taskUser -LogonType Interactive -RunLevel Limited");
        else if (task.RunAs == ScheduledTaskRunAs.SignedInUsers)
            script.Line("$principal = New-ScheduledTaskPrincipal -GroupId 'S-1-5-32-545' -RunLevel Limited");
        else
            script.Line("$principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest");

        script.Line("$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable " +
                    $"-ExecutionTimeLimit (New-TimeSpan -Minutes {Math.Max(0, task.TimeLimitMinutes)})")
            .Line("$register = @{ TaskName = $taskName; TaskPath = $taskPath; Action = $action; Trigger = $triggers; Principal = $principal; Settings = $settings; Force = $true }");
        if (!string.IsNullOrWhiteSpace(task.Description))
            script.Line($"$register.Description = {Quote(task.Description.Trim())}");
        script.Line("$null = Register-ScheduledTask @register")
            .Line("Write-Output \"Scheduled task registered: $taskPath$taskName\"");
        if (task.RunAfterInstall)
            script.Line("Start-ScheduledTask -TaskName $taskName -TaskPath $taskPath")
                .Line("Write-Output 'Scheduled task started once'");
    }

    /// <summary>SYSTEM and Administrators full control, Users read and execute, no inherited rights.</summary>
    private static void WriteProtectedFolder(ScriptBuilder script) => script
        .Line("$acl = New-Object System.Security.AccessControl.DirectorySecurity")
        .Line("$acl.SetAccessRuleProtection($true, $false)")
        .Line("foreach ($rule in @(@('S-1-5-18', 'FullControl'), @('S-1-5-32-544', 'FullControl'), @('S-1-5-32-545', 'ReadAndExecute'))) {")
        .Line("    $sid = New-Object System.Security.Principal.SecurityIdentifier($rule[0])")
        .Line("    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, $rule[1], 'ContainerInherit, ObjectInherit', 'None', 'Allow')))")
        .Line("}")
        .Line("Set-Acl -LiteralPath $taskFolder -AclObject $acl");

    public void WriteUninstall(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        var task = (ScheduledTaskComponent)component;
        script.Line().Line($"Write-Output {Quote($"Scheduled task uninstall: {task.Title}")}");
        WriteNames(script, task);
        script.Line("if (Get-ScheduledTask -TaskName $taskName -TaskPath $taskPath -ErrorAction SilentlyContinue) {")
            .Line("    Unregister-ScheduledTask -TaskName $taskName -TaskPath $taskPath -Confirm:$false")
            .Line("    Write-Output \"Scheduled task removed: $taskPath$taskName\"")
            .Line("}")
            .Line("if ([IO.File]::Exists($scriptFile)) { [IO.File]::Delete($scriptFile) }");
    }

    public void WriteDetection(ScriptBuilder script, PackageComponent component, PackageProject project)
    {
        WriteNames(script, (ScheduledTaskComponent)component);
        script.Line("if (-not (Get-ScheduledTask -TaskName $taskName -TaskPath $taskPath -ErrorAction SilentlyContinue)) { Exit-NotDetected }");
    }
}
