using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

/// <summary>Scheduled task: name, account, action (PowerShell code or program), triggers and options.</summary>
internal sealed class ScheduledTaskComponentEditor : EditorBase
{
    private readonly Font _codeFont = new("Consolas", 10f);

    public ScheduledTaskComponentEditor(ScheduledTaskComponent task, PackageProject project)
    {
        AddSection(Header(Icons.For(task.Kind), "Scheduled task", task.IsSystem
                ? "Machine-wide task in Task Scheduler under \\IntunePrepTool. Removed again when the app is uninstalled."
                : "Task for the user who installs the app. The user name is added to the task name, because task names are per device.",
            task, project));
        AddActionName(task, project);

        // ---- General
        AddSection(SubHeading("Task"));
        AddSection(Field("Task name", BoundTextBox(task.TaskName, v => task.TaskName = v, project, placeholder: "e.g. Contoso sync"),
            task.IsSystem ? "Shown in Task Scheduler under \\IntunePrepTool." : "Shown in Task Scheduler as \"<name> (<user>)\"."));
        AddSection(Field("Description (optional)", BoundTextBox(task.Description, v => task.Description = v, project)));

        if (task.IsSystem)
        {
            var runAs = Ui.Row(S(16));
            var system = new ModernRadioButton("SYSTEM (highest privileges)") { Checked = task.RunAs == ScheduledTaskRunAs.System };
            var users = new ModernRadioButton("Every signed-in user (limited rights)") { Checked = task.RunAs == ScheduledTaskRunAs.SignedInUsers };
            runAs.Controls.AddRange([system, users]);
            system.CheckedChanged += (_, _) => { if (system.Checked) { task.RunAs = ScheduledTaskRunAs.System; project.MarkDirty(); } };
            users.CheckedChanged += (_, _) => { if (users.Checked) { task.RunAs = ScheduledTaskRunAs.SignedInUsers; project.MarkDirty(); } };
            AddSection(Field("Run as", runAs,
                "Every signed-in user: one machine-wide task that runs as whoever is signed in (Users group). Use this for user tasks deployed to devices."));
        }
        else
        {
            AddSection(Paragraph("Runs as the user who installed the app, only while that user is signed in.", Theme.TextSecondary, Theme.Caption));
        }

        // ---- Action
        AddSection(SubHeading("Action"));
        var kind = Ui.Row(S(16));
        var ps = new ModernRadioButton("Run PowerShell code") { Checked = task.ActionKind == ScheduledTaskActionKind.PowerShellScript };
        var program = new ModernRadioButton("Start a program") { Checked = task.ActionKind == ScheduledTaskActionKind.Program };
        kind.Controls.AddRange([ps, program]);
        AddSection(kind);

        var psPanel = Ui.Stack();
        var importRow = Ui.Row(S(6));
        var import = new ModernButton("Import .ps1…") { AccessibleName = "Import task script" };
        var importInfo = Ui.Caption(string.Empty, S(380)).With(l => l.Margin = new Padding(S(8), S(8), 0, 0));
        importRow.Controls.AddRange([import, importInfo]);
        psPanel.Controls.Add(importRow);
        var code = new PowerShellCodeBox { AccessibleName = "Task code", Text = task.Code };
        var frame = new InputFrame(code, S(200)) { Width = S(540), BackColor = PowerShellCodeBox.Canvas, Margin = new Padding(0, S(8), 0, S(4)) };
        code.BackColor = PowerShellCodeBox.Canvas;
        code.ForeColor = PowerShellCodeBox.Plain;
        code.Font = _codeFont;
        psPanel.Controls.Add(frame);
        psPanel.Controls.Add(Ui.Caption(task.IsSystem
            ? "Saved with the package and installed to %ProgramData%\\IntunePrepTool\\ScheduledTasks (read-only for users)."
            : "Saved with the package and installed to %LOCALAPPDATA%\\IntunePrepTool\\ScheduledTasks.", S(540)));
        AddSection(psPanel);
        void UpdateImportInfo() => importInfo.Text = task.ImportedFileName is { } file ? $"Imported from {file}" : string.Empty;
        UpdateImportInfo();
        code.TextChanged += (_, _) => { task.Code = code.Text; project.MarkDirty(); };
        import.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "Import task script", Filter = "PowerShell script (*.ps1)|*.ps1" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var text = PowerShellScriptComponent.ReadScript(dialog.FileName);
                if (!string.IsNullOrWhiteSpace(code.Text) && MessageBox.Show(this, "Replace the current code?", "Scheduled task",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                task.ImportedFileName = Path.GetFileName(dialog.FileName);
                code.Text = text;
                UpdateImportInfo();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                MessageBox.Show(this, ex.Message, "Import task script", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };

        var programPanel = Ui.Stack();
        programPanel.Controls.Add(Field("Program", BoundTextBox(task.ProgramPath, v => task.ProgramPath = v, project,
            placeholder: @"e.g. %ProgramFiles%\Contoso\sync.exe"), "Full path on the device, without quotes. Environment variables are allowed."));
        programPanel.Controls.Add(Field("Arguments (optional)", BoundTextBox(task.ProgramArguments, v => task.ProgramArguments = v, project)));
        AddSection(programPanel);

        void ShowAction()
        {
            psPanel.Visible = ps.Checked;
            programPanel.Visible = program.Checked;
        }
        ps.CheckedChanged += (_, _) => { if (ps.Checked) { task.ActionKind = ScheduledTaskActionKind.PowerShellScript; project.MarkDirty(); } ShowAction(); };
        program.CheckedChanged += (_, _) => { if (program.Checked) { task.ActionKind = ScheduledTaskActionKind.Program; project.MarkDirty(); } ShowAction(); };
        ShowAction();

        // ---- Triggers
        AddSection(SubHeading("Triggers"));
        var triggers = Ui.Row(S(16));
        ModernCheckBox Trigger(string text, ScheduledTaskTrigger flag)
        {
            var box = new ModernCheckBox(text) { Checked = task.Triggers.HasFlag(flag) };
            box.CheckedChanged += (_, _) =>
            {
                task.Triggers = box.Checked ? task.Triggers | flag : task.Triggers & ~flag;
                project.MarkDirty();
            };
            triggers.Controls.Add(box);
            return box;
        }
        Trigger("At logon", ScheduledTaskTrigger.AtLogon);
        if (task.IsSystem) Trigger("At startup", ScheduledTaskTrigger.AtStartup);
        var daily = Trigger("Daily", ScheduledTaskTrigger.Daily);
        var weekly = Trigger("Weekly", ScheduledTaskTrigger.Weekly);
        AddSection(triggers);
        if (task.IsSystem)
            AddSection(Paragraph("At startup starts the task 0–30 seconds after Windows starts and requires Run as SYSTEM.", Theme.TextTertiary, Theme.Caption));

        var time = new DateTimePicker
        {
            Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true, Width = S(90),
            Value = DateTime.Today.Add((task.Time ?? new TimeOnly(9, 0)).ToTimeSpan()), AccessibleName = "Time"
        };
        time.ValueChanged += (_, _) => { task.Time = TimeOnly.FromDateTime(time.Value); project.MarkDirty(); };
        var timeField = Field("Time (device local time)", time);
        AddSection(timeField);

        var days = Ui.Row(S(10));
        foreach (var day in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
        {
            var box = new ModernCheckBox(day.ToString()[..3]) { Checked = task.Days.Contains(day), AccessibleName = day.ToString() };
            box.CheckedChanged += (_, _) =>
            {
                if (box.Checked && !task.Days.Contains(day)) task.Days.Add(day);
                if (!box.Checked) task.Days.Remove(day);
                project.MarkDirty();
            };
            days.Controls.Add(box);
        }
        var daysField = Field("Days", days);
        AddSection(daysField);

        void ShowSchedule()
        {
            timeField.Visible = daily.Checked || weekly.Checked;
            daysField.Visible = weekly.Checked;
            // Store the visible default time as soon as a time-based trigger is chosen.
            if (timeField.Visible && task.Time is null) task.Time = TimeOnly.FromDateTime(time.Value);
        }
        daily.CheckedChanged += (_, _) => ShowSchedule();
        weekly.CheckedChanged += (_, _) => ShowSchedule();
        ShowSchedule();

        // ---- Options
        AddSection(SubHeading("Options"));
        var runNow = new ModernCheckBox("Run the task once at the end of the installation") { Checked = task.RunAfterInstall, Margin = new Padding(0, S(2), 0, S(6)) };
        runNow.CheckedChanged += (_, _) => { task.RunAfterInstall = runNow.Checked; project.MarkDirty(); };
        AddSection(runNow);
        var limit = new NumericUpDown { Minimum = 0, Maximum = 10080, Value = Math.Clamp(task.TimeLimitMinutes, 0, 10080), Width = S(90), AccessibleName = "Time limit in minutes" };
        limit.ValueChanged += (_, _) => { task.TimeLimitMinutes = (int)limit.Value; project.MarkDirty(); };
        AddSection(Field("Stop the task after (minutes)", limit, "0 = no limit. The task also starts as soon as possible after a missed run and runs on battery."));

        AddSection(SubHeading("Status"));
        AddStatusSection(task.Validate);
        LayoutSections();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _codeFont.Dispose();
    }
}
