using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.App.Shell;

namespace IntunePrepTool.App.Views;

internal sealed class PackageTestForm : DialogForm
{
    private readonly PackageTestRunner _runner;
    private readonly ModernButton _run;
    private readonly ModernButton _close = new("Close");
    private readonly Label _state = Ui.Text("Ready for review", Theme.BodyStrong);
    private readonly RichTextBox _output = CodeBox("Live output");
    private readonly Font _codeFont = new("Consolas", 10f);
    private bool _running;
    private readonly bool _elevated;
    private readonly ExeComponent[] _installers;
    private readonly ModernButton _rescan = new("Rescan uninstall entries");
    private readonly UninstallSnapshot _snapshot = new();
    internal event Action<ExeComponent, UninstallSuggestion>? UninstallFound;

    public string? ResultText { get; private set; }

    public PackageTestForm(GeneratedApp generated, bool uninstall) : this(generated, uninstall, false) { }

    public PackageTestForm(GeneratedApp generated, bool uninstall, bool singleAction)
    {
        _installers = uninstall ? [] : generated.App.Components.OfType<ExeComponent>().ToArray();
        var action = uninstall ? "uninstall" : "install";
        var file = uninstall ? generated.UninstallScript : generated.InstallScript;
        _runner = new PackageTestRunner(file);
        _elevated = generated.App.Context == InstallContext.System;
        Text = $"Test {action}  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(1020), S(728));
        MinimumSize = new Size(S(780), S(580));
        Padding = new Padding(S(22), S(16), S(22), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 66));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var header = Ui.Row(S(2));
        header.Controls.Add(Ui.Text(generated.App.DisplayName, Theme.Title, Theme.Text, S(475)));
        header.Controls.Add(Ui.Text(generated.App.Version, Theme.SectionTitle, Theme.TextSecondary)
            .With(l => l.Margin = new Padding(S(10), S(7), S(14), 0)));
        var badge = new Pill { Margin = new Padding(0, S(6), 0, 0) };
        badge.Set($"{generated.App.Context} app · {generated.App.Architecture.DisplayName()}", Theme.ContextColor(generated.App.Context),
            Theme.ContextSubtle(generated.App.Context), Icons.For(generated.App.Context));
        header.Controls.Add(badge);
        layout.Controls.Add(header, 0, 0);
        var identity = _elevated ? "local administrator (not SYSTEM)" : "current Windows account";
        var scope = singleAction ? "only this EXE" : $"the entire {generated.App.Context} {generated.App.Architecture.DisplayName()} app";
        layout.Controls.Add(Ui.Text($"Test as {identity}. Run {action} applies {scope} to this PC.",
            Theme.Body, Theme.TextSecondary, S(690)).With(l => l.Margin = new Padding(0, 0, 0, S(15))), 0, 1);

        var steps = uninstall ? generated.UninstallSteps : generated.InstallSteps;
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(218)));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(body, 0, 2);
        var rail = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(10), S(14), S(10), S(10)), Margin = new Padding(0, 0, S(12), 0) };
        var order = Ui.Section("Execution order").With(l => { l.Dock = DockStyle.Top; l.Padding = new Padding(S(6), 0, 0, S(12)); });
        var list = new ListBox
        {
            AccessibleName = "Execution order", Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed,
            BorderStyle = BorderStyle.None, BackColor = Theme.Surface, IntegralHeight = false, ItemHeight = S(42)
        };
        list.Items.Add(Path.GetFileName(file));
        foreach (var step in steps) list.Items.Add(step.Title);
        list.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var selected = (e.State & DrawItemState.Selected) != 0;
            var r = e.Bounds;
            using var brush = new SolidBrush(Theme.Surface);
            e.Graphics.FillRectangle(brush, r);
            if (selected) Painting.FillRounded(e.Graphics, Theme.AccentSubtle, Rectangle.Inflate(r, 0, -S(2)), S(6));
            var marker = new Rectangle(r.Left + S(4), r.Top, S(28), r.Height);
            if (e.Index == 0) Icons.Draw(e.Graphics, Icons.Code, 10, Theme.Accent, marker);
            else TextRenderer.DrawText(e.Graphics, e.Index.ToString("00"), Theme.CaptionStrong, marker, Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(e.Graphics, list.Items[e.Index]?.ToString(), selected ? Theme.BodyStrong : Theme.Body,
                new Rectangle(r.Left + S(36), r.Top, r.Width - S(40), r.Height), selected ? Theme.Accent : Theme.Text,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        };
        rail.Controls.Add(list);
        rail.Controls.Add(order);
        body.Controls.Add(rail, 0, 0);

        var code = new Card { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(S(14), S(10), S(14), S(14)),
            BackColor = PowerShellCodeBox.Canvas, BorderColor = PowerShellCodeBox.Canvas };
        var caption = new Label { Dock = DockStyle.Top, Height = S(32), Font = Theme.BodyStrong,
            AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.FromArgb(125, 214, 225) };
        var preview = new PowerShellCodeBox
        {
            AccessibleName = "Script preview", ReadOnly = true, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
        preview.Font = _output.Font = _codeFont;
        code.Controls.Add(preview);
        code.Controls.Add(caption);
        body.Controls.Add(code, 1, 0);
        var sources = steps.Select(s => s.ActionFile == null ? null :
            File.ReadAllText(Path.Combine(generated.SourceFolder, s.ActionFile))).ToArray();
        list.SelectedIndexChanged += (_, _) =>
        {
            int index = list.SelectedIndex;
            if (index < 0) return;
            var step = index == 0 ? null : steps[index - 1];
            var source = index == 0 ? null : sources[index - 1];
            var name = source == null ? Path.GetFileName(file) : "PowerShell action";
            caption.Text = (step == null ? name : $"{index:00}   {step.Title}   /   {name}") + "     ·     Read-only";
            preview.Text = source ?? _runner.Preview;
            var line = step != null && source == null ? step.LineIndex : 0;
            var offset = Math.Max(0, preview.GetFirstCharIndexFromLine(line));
            preview.Select(offset, line > 0 ? preview.Lines.ElementAtOrDefault(line)?.Length ?? 0 : 0);
            preview.ScrollToCaret();
        };
        list.SelectedIndex = 0;

        var console = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(16), S(12)), Margin = new Padding(0, S(12), 0, 0) };
        console.Controls.Add(_output);
        console.Controls.Add(Ui.Section("Live output").With(l => { l.Dock = DockStyle.Top; l.Padding = new Padding(0, 0, 0, S(8)); }));
        layout.Controls.Add(console, 0, 3);
        Append($"Source: {generated.SourceFolder}");
        if (_installers.Length > 0) Append("Uninstall helper: local before/after exports will be compared after installation.");

        var footer = new TableLayoutPanel { ColumnCount = 4, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(14), 0, 0) };
        _rescan.Visible = false;
        _rescan.Click += async (_, _) => await ReviewChanges();
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _state.Anchor = AnchorStyles.Left;
        _run = new ModernButton($"Run {action}", ButtonVariant.Primary, Icons.Play);
        _run.Click += async (_, _) => await RunTestAsync();
        _close.Click += (_, _) => Close();
        footer.Controls.Add(_state, 0, 0);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_rescan, 1, 0);
        footer.Controls.Add(_run, 2, 0);
        footer.Controls.Add(_close, 3, 0);
        layout.Controls.Add(footer, 0, 4);
        FormClosing += (_, e) => { if (_running && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
    }

    private static RichTextBox CodeBox(string label) => new()
    {
        AccessibleName = label, ReadOnly = true, DetectUrls = false, WordWrap = false,
        BackColor = Theme.Surface, ForeColor = Theme.Text, BorderStyle = BorderStyle.None,
        Dock = DockStyle.Fill, Margin = Padding.Empty, ScrollBars = RichTextBoxScrollBars.Both
    };

    private void Append(string line)
    {
        if (IsDisposed) return;
        _output.AppendText(line + Environment.NewLine);
        _output.SelectionStart = _output.TextLength;
        _output.ScrollToCaret();
    }

    private async Task ReviewChanges()
    {
        _running = true;
        _close.Enabled = _rescan.Enabled = false;
        try
        {
            Append("Comparing installed applications…");
            var changes = await Task.Run(() =>
            {
                _snapshot.Capture(true);
                return _snapshot.Compare();
            });
            var relevant = changes.Where(c => c.Entry.Context == _installers[0].Context).ToArray();
            Append($"Uninstall entries: {relevant.Length} new or changed in {_installers[0].Context}, {changes.Count - relevant.Length} in the other context.");
            if (_snapshot.Warnings.Count > 0) Append($"Partial registry scan: {_snapshot.Warnings[0]}");
            using var review = new UninstallReviewForm(_installers, relevant, _snapshot.Warnings.Count == 0);
            if (review.ShowDialog(this) == DialogResult.OK && review.Target is { } exe && review.Suggestion is { } selection)
            {
                UninstallFound?.Invoke(exe, selection);
                Append($"Updated {exe.Title}. Close this window to review the parameters and save your package.");
            }
        }
        catch (Exception ex) { Append($"Uninstall comparison failed: {ex.Message}"); }
        finally
        {
            _rescan.Visible = true;
            _running = false;
            _rescan.Enabled = _close.Enabled = true;
        }
    }

    private async Task RunTestAsync()
    {
        if (_running) return;
        _running = true;
        _run.Enabled = _close.Enabled = false;
        _state.Text = "Running…";
        Append($"Started at {DateTime.Now:T}");
        try
        {
            if (_installers.Length > 0)
            {
                Append("Exporting uninstall entries before installation…");
                await Task.Run(() => _snapshot.Capture(false));
                Append($"Local exports: {_snapshot.DirectoryPath}");
            }
            var result = await _runner.RunAsync(_elevated, new Progress<string>(Append));
            ResultText = PackageTestRunner.Describe(result);
            _state.ForeColor = result.Cancelled ? Theme.TextSecondary : result.ExitCode switch
            {
                0 => Theme.Success,
                3010 or 1641 => Theme.Warning,
                _ => Theme.Danger
            };
            if (_installers.Length > 0 && !result.Cancelled && result.ExitCode is 0 or 3010)
            {
                _state.Text = ResultText;
                await ReviewChanges();
            }
            else if (_installers.Length > 0 && !result.Cancelled)
            {
                try { await Task.Run(() => _snapshot.Capture(true)); }
                catch (Exception ex) { Append($"Final export failed: {ex.Message}"); }
                Append("No uninstall settings were suggested because installation did not complete successfully.");
            }
        }
        catch (Exception ex)
        {
            Append(ex.Message);
            ResultText = "Test could not be completed.";
            _state.ForeColor = Theme.Danger;
        }
        finally
        {
            _running = false;
            _close.Enabled = true;
            _state.Text = ResultText;
            Append(ResultText ?? "Test ended.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _codeFont.Dispose();
    }
}
