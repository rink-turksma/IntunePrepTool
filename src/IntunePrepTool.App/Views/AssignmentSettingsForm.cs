using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

/// <summary>Start, deadline, restart grace period and download priority of one assignment, with the names that Intune uses.</summary>
internal sealed class AssignmentSettingsForm : DialogForm
{
    private readonly ModernComboBox _zone = new() { Width = S(260), AccessibleName = "Time zone" };
    private readonly ModernCheckBox _hasStart = new("Available from"), _hasDeadline = new("Deadline"), _hasGrace = new("Restart grace period"), _hasSnooze = new("The user can snooze, for");
    private readonly DateTimePicker _start = Picker("Available from"), _deadline = Picker("Deadline");
    private readonly NumericUpDown _grace = Minutes("Restart grace period in minutes", 1440), _countdown = Minutes("Countdown in minutes", 15), _snooze = Minutes("Snooze in minutes", 240);
    private readonly ModernComboBox _download = new() { Width = S(360), AccessibleName = "Delivery optimization priority" };
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Fill };

    internal AppAssignment Result { get; private set; }

    private static DateTimePicker Picker(string name) => new()
    {
        Format = DateTimePickerFormat.Custom, CustomFormat = "ddd d MMM yyyy  HH:mm", Width = S(220), Font = Theme.Body, AccessibleName = name,
        MinDate = new DateTime(2000, 1, 1)
    };

    private static NumericUpDown Minutes(string name, int value) => new()
    {
        Minimum = 1, Maximum = AppAssignment.MaxRestartGrace, Value = value, Width = S(80), Font = Theme.Body, AccessibleName = name
    };

    internal AssignmentSettingsForm(AppAssignment value)
    {
        Result = value.Clone();
        Text = "Assignment settings  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(660), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 3; i++) layout.RowStyles.Add(new RowStyle(i == 0 ? SizeType.Percent : SizeType.AutoSize, 100));
        Controls.Add(layout);
        var body = Ui.Stack();
        layout.Controls.Add(body, 0, 0);

        body.Controls.Add(Ui.Section("Schedule"));
        body.Controls.Add(Line(_hasStart, _start));
        body.Controls.Add(Line(_hasDeadline, _deadline));
        body.Controls.Add(Line(Ui.Text("Time zone"), _zone));
        body.Controls.Add(Ui.Caption(value.Intent switch
        {
            AssignmentIntent.Available => "An available app has no deadline: the user decides when to install it.",
            AssignmentIntent.Uninstall => "An uninstall has only a deadline.",
            _ => "Without a time the app is available and installed as soon as possible. With a start and a deadline, the device downloads first and installs at the deadline."
        }, S(600)).With(l => l.Margin = new Padding(0, 0, 0, S(14))));
        body.Controls.Add(Ui.Section("Restart"));
        body.Controls.Add(Line(_hasGrace, _grace, Ui.Text("minutes")));
        body.Controls.Add(Line(Ui.Text("Show the countdown"), _countdown, Ui.Text("minutes before the restart")));
        body.Controls.Add(Line(_hasSnooze, _snooze, Ui.Text("minutes")));
        body.Controls.Add(Ui.Caption("Only used when the device restart behavior of the app lets Intune restart the device: based on return codes, or a mandatory restart.", S(600)).With(l => l.Margin = new Padding(0, 0, 0, S(14))));
        body.Controls.Add(Ui.Section("Download"));
        body.Controls.Add(_download.With(c => c.Margin = new Padding(0, S(6), 0, 0)));
        layout.Controls.Add(_message, 0, 1);
        var ok = new ModernButton("OK", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel");
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(8), 0, 0) };
        footer.Controls.Add(cancel);
        footer.Controls.Add(ok.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 2);

        _zone.Items.AddRange(["UTC", "Time of the device"]);
        _zone.SelectedIndex = value.DeviceTime || value is { AvailableFrom: null, Deadline: null } ? 1 : 0;
        _download.Items.AddRange(["Content download in background (default)", "Content download in foreground"]);
        _download.SelectedIndex = value.Foreground ? 1 : 0;
        var tomorrow = DateTime.Today.AddDays(1);
        _start.Value = value.AvailableFrom ?? tomorrow.AddHours(8);
        _deadline.Value = value.Deadline ?? tomorrow.AddDays(7).AddHours(8);
        _hasStart.Checked = value.AvailableFrom is not null;
        _hasDeadline.Checked = value.Deadline is not null;
        _hasGrace.Checked = value.RestartGrace is not null;
        _hasSnooze.Checked = value.RestartGrace is null || value.RestartSnooze is not null;
        Set(_grace, value.RestartGrace);
        Set(_countdown, value.RestartCountdown);
        Set(_snooze, value.RestartSnooze);
        _hasStart.Enabled = value.Intent != AssignmentIntent.Uninstall;
        _hasDeadline.Enabled = value.Intent != AssignmentIntent.Available;
        foreach (var box in new[] { _hasStart, _hasDeadline, _hasGrace, _hasSnooze }) box.CheckedChanged += (_, _) => Follow();
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        AcceptButton = ok;
        CancelButton = cancel;
        Follow();

        static void Set(NumericUpDown box, int? minutes) { if (minutes is { } m) box.Value = Math.Clamp(m, (int)box.Minimum, (int)box.Maximum); }
        static Control Line(params Control[] parts)
        {
            // The first part has a fixed width, so that the fields are below each other.
            var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(6)) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(210)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var fields = Ui.Row();
            foreach (var part in parts)
            {
                if (part is Label) part.Margin = new Padding(0, S(5), 0, 0);
                else if (part != parts[0]) part.Margin = new Padding(0, S(2), S(8), 0);
                if (part != parts[0]) fields.Controls.Add(part);
            }
            row.Controls.Add(parts[0], 0, 0);
            row.Controls.Add(fields, 1, 0);
            return row;
        }
    }

    private void Follow()
    {
        _start.Enabled = _hasStart.Checked;
        _deadline.Enabled = _hasDeadline.Checked;
        _zone.Enabled = _hasStart.Checked || _hasDeadline.Checked;
        _grace.Enabled = _countdown.Enabled = _hasSnooze.Enabled = _hasGrace.Checked;
        _snooze.Enabled = _hasGrace.Checked && _hasSnooze.Checked;
        _message.Visible = false;
    }

    private void Accept()
    {
        static DateTime? Time(ModernCheckBox on, DateTimePicker picker) =>
            on.Checked ? DateTime.SpecifyKind(picker.Value.Date.AddHours(picker.Value.Hour).AddMinutes(picker.Value.Minute), DateTimeKind.Unspecified) : null;
        var result = Result.Clone();
        (result.AvailableFrom, result.Deadline) = (Time(_hasStart, _start), Time(_hasDeadline, _deadline));
        result.DeviceTime = _zone.Enabled && _zone.SelectedIndex == 1;
        result.RestartGrace = _hasGrace.Checked ? (int)_grace.Value : null;
        result.RestartCountdown = _hasGrace.Checked ? (int)_countdown.Value : null;
        result.RestartSnooze = _snooze.Enabled ? (int)_snooze.Value : null;
        result.Foreground = _download.SelectedIndex == 1;
        // The target is chosen in the window behind this one.
        var check = result.Clone();
        (check.Source, check.Target, check.FilterId) = (null, AssignmentTargetKind.AllDevices, null);
        if (check.Validate().FirstOrDefault() is { } problem)
        {
            _message.Show(StatusKind.Danger, "Check the settings", problem);
            return;
        }
        Result = result;
        DialogResult = DialogResult.OK;
    }
}
