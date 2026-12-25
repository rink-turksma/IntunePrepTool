using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.App.Shell;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Sandbox;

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

    // Windows Sandbox: a choice next to the test on this PC.
    private readonly GeneratedApp _generated;
    private readonly bool _uninstall;
    private readonly AppSettings? _settings;
    private readonly ModernRadioButton _here = new("This PC");
    private readonly ModernRadioButton _sandbox = new("Windows Sandbox (clean, temporary Windows)");
    private readonly ModernCheckBox _network = new("Internet in the Sandbox") { Checked = true };
    private readonly ModernButton _setup = new("Set up Windows Sandbox…");
    private readonly ModernButton _closeSandbox = new("Close Sandbox") { Visible = false };
    private readonly Label _scope = Ui.Text("", Theme.Body, Theme.TextSecondary, S(940));
    private readonly string _localScope;
    private SandboxSession? _session;
    private SandboxTest? _test;
    private CancellationTokenSource? _stop;
    private bool _installedInSandbox, _scanned;

    /// <summary>The user wants to install Windows Sandbox first.</summary>
    public bool OpenPrerequisites { get; private set; }

    public PackageTestForm(GeneratedApp generated, bool uninstall) : this(generated, uninstall, false) { }

    public PackageTestForm(GeneratedApp generated, bool uninstall, bool singleAction, AppSettings? settings = null)
    {
        _generated = generated;
        _uninstall = uninstall;
        _settings = settings;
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
        _localScope = $"Test as {identity}. Run {action} applies {scope} to this PC.";
        var where = Ui.Stack(S(12));
        var choice = Ui.Row();
        choice.Controls.AddRange([Ui.Text("Test on", Theme.BodyStrong).With(l => l.Margin = new Padding(0, S(6), S(14), 0)), _here, _sandbox, _network, _setup]);
        where.Controls.AddRange([choice, _scope]);
        layout.Controls.Add(where, 0, 1);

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

        var footer = new TableLayoutPanel { ColumnCount = 5, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(14), 0, 0) };
        _rescan.Visible = false;
        _rescan.Click += async (_, _) => { if (_running) return; if (_sandbox.Checked) await RescanSandbox(); else await ReviewChanges(); };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _state.Anchor = AnchorStyles.Left;
        _run = new ModernButton($"Run {action}", ButtonVariant.Primary, Icons.Play);
        _run.Click += async (_, _) => await RunTestAsync();
        _close.Click += (_, _) => { if (_stop != null) { _stop.Cancel(); _close.Enabled = false; _state.Text = "Stopping…"; } else Close(); };
        _closeSandbox.Click += (_, _) => EndSandbox("Sandbox closed.");
        _setup.Click += (_, _) => { OpenPrerequisites = true; Close(); };
        _network.Checked = settings?.SandboxNetwork ?? true;
        (settings?.TestInSandbox == true && WindowsSandboxPrerequisite.IsAvailable ? _sandbox : _here).Checked = true;
        _sandbox.CheckedChanged += (_, _) => RefreshMode();
        RefreshMode();
        footer.Controls.Add(_state, 0, 0);
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_rescan, 1, 0);
        footer.Controls.Add(_closeSandbox, 2, 0);
        footer.Controls.Add(_run, 3, 0);
        footer.Controls.Add(_close, 4, 0);
        layout.Controls.Add(footer, 0, 4);
        FormClosing += (_, e) => { if (_running && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
    }

    private void RefreshMode()
    {
        var sandbox = _sandbox.Checked;
        var available = WindowsSandboxPrerequisite.IsAvailable;
        _network.Visible = sandbox && available;
        _setup.Visible = sandbox && !available;
        _network.Enabled = _session == null;
        var managers = _generated.App.Components.Any(c => c.Kind is ComponentKind.Winget or ComponentKind.Chocolatey);
        _scope.Text = !sandbox ? _localScope : !available ? "Windows Sandbox is not installed on this PC. It is free and part of Windows Pro, Enterprise and Education." :
            (_uninstall ? "Installs, detects, uninstalls and detects again" : "Installs the app and checks the detection") +
            $" in a new Windows, as {(_elevated ? "SYSTEM, just like Intune" : "the signed-in user")}. Your PC stays unchanged." +
            (managers ? " Winget and Chocolatey are not part of the Sandbox: those actions fail there." : "");
        _run.Text = !sandbox ? _uninstall ? "Run uninstall" : "Run install" :
            _installedInSandbox ? "Test uninstall too" : _session != null || ResultText != null ? "Test again" : "Test in Sandbox";
        _run.Enabled = !_running && (!sandbox || available);
        _here.Enabled = _sandbox.Enabled = !_running;
        _closeSandbox.Visible = _session != null && !_running;
        // An installer can finish in the background; the button then finds what came later.
        _rescan.Visible = _installers.Length > 0 && !_running && (sandbox ? _session != null && _test?.Installed == true : _scanned);
        _close.Text = _running && sandbox ? "Stop test" : "Close";
        _close.Enabled = !_running || sandbox;
    }

    /// <summary>Everything in the Sandbox is gone after this.</summary>
    private void EndSandbox(string? message = null)
    {
        _session?.Dispose();
        _session = null;
        _test = null;
        _installedInSandbox = false;
        if (message != null) Append(message);
        if (!IsDisposed) RefreshMode();
    }

    private async Task RunInSandboxAsync()
    {
        _running = true;
        using var stop = _stop = new CancellationTokenSource();
        _state.ForeColor = Theme.Text;
        _state.Text = _installedInSandbox ? "Uninstalling in the Sandbox…" : "Starting Windows Sandbox…";
        var output = new Progress<string>(Append);
        var next = _installedInSandbox;
        SandboxTestResult? result = null;
        if (!next && _session != null) EndSandbox();
        RefreshMode();
        try
        {
            if (!next)
            {
                if (_settings != null)
                {
                    _settings.SandboxNetwork = _network.Checked;
                    _settings.TestInSandbox = true;
                    _settings.Save();
                }
                _output.Clear();
                Append("Starting a new Windows Sandbox. This usually takes less than a minute…");
                var options = new SandboxOptions { Apps = [SandboxApp.From(_generated)], Network = _network.Checked };
                await SandboxSession.Closing.WaitAsync(stop.Token);
                _session = await Task.Run(() => SandboxSession.Create(options, ct: stop.Token, progress: output));
                await _session.StartAsync(stop.Token);
                if (_session.Note is { } note) Append(note);
                _test = new SandboxTest(_session.Channel) { CompareApps = _installers.Length > 0 };
                _state.Text = "Testing in the Sandbox…";
                result = await _test.InstallAsync(output, stop.Token);
            }
            if (result?.Success != false && (_uninstall || next)) result = await _test!.UninstallAsync(output, stop.Token);
            _installedInSandbox = result!.Success && !_uninstall && !next && _generated.UninstallScript.Length > 0;
            ResultText = result.Text;
            _state.ForeColor = !result.Success ? Theme.Danger : result.Warning ? Theme.Warning : Theme.Success;
            Append("");
            Append(result.Text);
            if (result.Success && (_uninstall || next)) EndSandbox("The Sandbox is closed.");
            else Append("The Sandbox stays open, so that you can look around. It is thrown away when you close it.");
            if (_installers.Length > 0 && !next)
            {
                if (_test?.Installed == true)
                {
                    _state.Text = ResultText;
                    await ReviewSandboxChanges(stop.Token);
                }
                else Append("No uninstall settings were suggested because installation did not complete successfully.");
            }
        }
        catch (OperationCanceledException)
        {
            ResultText = "Test stopped.";
            _state.ForeColor = Theme.TextSecondary;
            EndSandbox("Test stopped. The Sandbox closes.");
        }
        catch (Exception ex)
        {
            ResultText = ex is SandboxClosedException ? "The Sandbox was closed before the test was ready." : "The test in the Sandbox could not be completed.";
            _state.ForeColor = Theme.Danger;
            EndSandbox(ex.Message);
        }
        finally
        {
            _stop = null;
            _running = false;
            if (!IsDisposed)
            {
                _state.Text = ResultText;
                RefreshMode();
            }
        }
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
            if (_snapshot.Warnings.Count > 0) Append($"Partial registry scan: {_snapshot.Warnings[0]}");
            Review(changes, _snapshot.Warnings.Count == 0);
        }
        catch (Exception ex) { Append($"Uninstall comparison failed: {ex.Message}"); }
        finally
        {
            _scanned = _rescan.Visible = true;
            _running = false;
            _rescan.Enabled = _close.Enabled = true;
        }
    }

    private void Review(IReadOnlyList<UninstallSuggestion> changes, bool complete)
    {
        var relevant = changes.Where(c => c.Entry.Context == _installers[0].Context).ToArray();
        Append($"Uninstall entries: {relevant.Length} new or changed in {_installers[0].Context}, {changes.Count - relevant.Length} in the other context.");
        using var review = new UninstallReviewForm(_installers, relevant, complete);
        if (review.ShowDialog(this) == DialogResult.OK && review.Target is { } exe && review.Suggestion is { } selection)
        {
            UninstallFound?.Invoke(exe, selection);
            Append($"Updated {exe.Title}. Close this window to review the parameters and save your package.");
        }
    }

    private async Task ReviewSandboxChanges(CancellationToken ct)
    {
        Append("Comparing installed applications in the Sandbox…");
        IReadOnlyList<UninstallSuggestion> changes;
        try { changes = await _test!.FindUninstallAsync(ct); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            Append($"Uninstall comparison failed: {ex.Message}");
            return;
        }
        Review(changes, complete: true);
    }

    private async Task RescanSandbox()
    {
        if (_running) return;
        _running = true;
        using var stop = _stop = new CancellationTokenSource();
        RefreshMode();
        try { await ReviewSandboxChanges(stop.Token); }
        catch (OperationCanceledException) { }
        catch (SandboxClosedException ex) { EndSandbox(ex.Message); }
        finally
        {
            _stop = null;
            _running = false;
            if (!IsDisposed) RefreshMode();
        }
    }

    private async Task RunTestAsync()
    {
        if (_running) return;
        if (_sandbox.Checked) { await RunInSandboxAsync(); return; }
        if (_settings is { TestInSandbox: true }) { _settings.TestInSandbox = false; _settings.Save(); }
        _running = true;
        _run.Enabled = _close.Enabled = _here.Enabled = _sandbox.Enabled = false;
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
            _close.Enabled = _here.Enabled = _sandbox.Enabled = true;
            _state.Text = ResultText;
            Append(ResultText ?? "Test ended.");
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _codeFont.Dispose();
        _session?.Dispose();
    }
}
