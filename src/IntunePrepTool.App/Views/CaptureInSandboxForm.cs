using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Sandbox;

namespace IntunePrepTool.App.Views;

/// <summary>On the PC: starts the Sandbox for a capture, shows what happens there and receives the chosen changes.</summary>
internal sealed class CaptureInSandboxForm : DialogForm
{
    private readonly IReadOnlyList<GeneratedApp> _apps;
    private readonly AppSettings _settings;
    private readonly PackageArchitecture _view;
    private readonly (StatusIcon Icon, Label Title, Label Text)[] _steps;
    private readonly ModernButton _close = new("Cancel");
    private readonly ModernCheckBox _network;
    private readonly ModernCheckBox _separate = new("Save as a separate settings package") { Margin = Padding.Empty };
    private readonly ModernButton _start = new("Start", ButtonVariant.Primary, Icons.Play);
    private readonly CancellationTokenSource _stop = new();
    private bool _running;
    private readonly string? _chat;
    private int _reports;

    /// <summary>The open session; the caller copies the files and then disposes it, which closes the Sandbox.</summary>
    public SandboxSession? Session { get; private set; }
    public SandboxCapture? Result { get; private set; }

    /// <summary>The changes become a package of their own, for an app that something else installs and updates.</summary>
    public bool Separate => _separate.Checked;

    /// <summary>Something went wrong; the user has read it here.</summary>
    public bool Failed => Reason != null;

    /// <summary>One of the codes of <see cref="CaptureProblem"/>.</summary>
    public string? Reason { get; private set; }

    /// <param name="chat">The folder of a request of an AI client: the capture starts by itself and the user follows it in the chat.</param>
    public CaptureInSandboxForm(IReadOnlyList<GeneratedApp> apps, AppSettings settings, PackageArchitecture view, string? chat = null)
    {
        _chat = chat;
        _apps = apps;
        _settings = settings;
        _view = view;
        Text = "Capture in Windows Sandbox  ·  IntunePrepTool";
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Canvas;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = true;
        MaximizeBox = false;
        ShowInTaskbar = chat != null;
        StartPosition = chat != null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
        ClientSize = new Size(S(620), S(430));
        Padding = new Padding(S(24), S(20), S(24), S(18));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        Controls.Add(layout);
        var head = Ui.Stack(S(14));
        head.Controls.Add(Ui.Text("Capture settings in a clean Windows", Theme.Title, Theme.Text, S(560)));
        head.Controls.Add(Ui.Secondary("Set up the app once in Windows Sandbox. IntunePrepTool finds what changed and adds it to the package. Your own PC stays unchanged.", S(560)));
        layout.Controls.Add(head, 0, 0);

        var names = string.Join(" and ", apps.Select(a => a.App.DisplayName).Distinct());
        var texts = new[]
        {
            ("Start Windows Sandbox", "A new, empty Windows. This usually takes less than a minute."),
            ($"Install {names}", "Your package installs by itself in the Sandbox."),
            ("You: set up the app in the Sandbox", chat == null ? "Change the settings, close the app and click Show my changes." : "Change the settings, close the app and say in the chat that you are ready, or click Show my changes."),
            ("Add the changes to the package", "Registry values and files that you choose. The Sandbox then closes by itself.")
        };
        var list = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent };
        list.ColumnStyles.Add(new(SizeType.AutoSize));
        list.ColumnStyles.Add(new(SizeType.Percent, 100));
        _steps = new (StatusIcon, Label, Label)[texts.Length];
        for (var i = 0; i < texts.Length; i++)
        {
            var icon = new StatusIcon(S(22)) { Number = i + 1, Margin = new Padding(0, S(2), S(12), S(20)) };
            var words = Ui.Stack(S(10));
            _steps[i] = (icon, Ui.Text(texts[i].Item1, Theme.BodyStrong, Theme.Text, S(500)), Ui.Text(texts[i].Item2, Theme.Body, Theme.TextSecondary, S(500)));
            words.Controls.AddRange([_steps[i].Title, _steps[i].Text]);
            list.Controls.Add(icon, 0, i);
            list.Controls.Add(words, 1, i);
        }
        layout.Controls.Add(list, 0, 1);

        var footer = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, AutoSize = true };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        _network = new ModernCheckBox("Internet in the Sandbox") { Checked = settings.SandboxNetwork, Margin = new Padding(0, 0, 0, S(4)) };
        var options = Ui.Stack();
        options.Anchor = AnchorStyles.Left;
        options.Controls.AddRange([_network, _separate]);
        footer.Controls.Add(options, 0, 0);
        footer.Controls.Add(_start, 1, 0);
        footer.Controls.Add(_close, 2, 0);
        layout.Controls.Add(footer, 0, 2);
        _start.Click += async (_, _) => await RunAsync();
        if (chat != null) Shown += async (_, _) => await RunAsync();
        _close.Click += (_, _) => Close();
        FormClosing += (_, e) =>
        {
            if (!_running) return;
            e.Cancel = true; // RunAsync ends the Sandbox and closes this window
            _stop.Cancel();
            _close.Enabled = false;
        };
    }

    private void Report(CaptureState state)
    {
        if (_chat != null) (state with { Number = ++_reports }).Write(_chat);
    }

    private void Step(int current, StatusKind kind = StatusKind.Busy, string? text = null)
    {
        for (var i = 0; i < _steps.Length; i++) _steps[i].Icon.Kind = i < current ? StatusKind.Success : i == current ? kind : StatusKind.Neutral;
        if (text != null && current < _steps.Length)
        {
            _steps[current].Text.Text = text;
            _steps[current].Text.ForeColor = kind == StatusKind.Danger ? Theme.Danger : Theme.TextSecondary;
        }
    }

    private async Task RunAsync()
    {
        _running = true;
        _start.Visible = _network.Visible = _separate.Visible = false;
        _settings.SandboxNetwork = _network.Checked;
        _settings.Save();
        var step = 0;
        try
        {
            var token = _stop.Token;
            Step(0);
            await SandboxSession.Closing.WaitAsync(token);
            var progress = new Progress<string>(text => { if (step == 0) _steps[0].Text.Text = text; });
            Session = await Task.Run(() => SandboxSession.Create(new SandboxOptions
            {
                Apps = [.. _apps.Select(SandboxApp.From)], Network = _network.Checked, Theme = _settings.ThemeName, MachineView = _view,
                CaptureToolFolder = SandboxTool.Prepare(token), Chat = _chat != null
            }, ct: token, progress: progress));
            await Session.StartAsync(token);
            Step(step = 1);
            CaptureState? last = null;
            var asked = 0;
            while (!SandboxCapture.IsReady(Session.ResultFolder))
            {
                await Task.Delay(500, token);
                Session.Channel.CheckAlive();
                if (_chat != null && CaptureStep.Read(_chat) is { } wish && wish.Number > asked)
                {
                    // Windows can hold the shared folder for a moment. The work of the user must not end there: try again in the next round.
                    try { Session.Send(wish); asked = wish.Number; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CaptureProblem.Log("send", ex); }
                }
                if (CaptureState.Read(Session.ResultFolder) is not { } state || state == last) continue;
                last = state;
                Report(state);
                switch (state.Name)
                {
                    case CaptureState.Setup: Step(step = 2); break;
                    case CaptureState.Review: Step(step = 2, text: "Choose the changes in the Sandbox and click Add to package."); break;
                    case CaptureState.Stopped: throw new OperationCanceledException("Stopped in the Sandbox.");
                }
            }
            Step(step = 3);
            Result = await Task.Run(() => SandboxCapture.Read(Session.ResultFolder), token);
            _running = false;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException)
        {
            _running = false;
            Close();
        }
        catch (Exception ex)
        {
            _running = false;
            Session?.Dispose();
            Session = null;
            Reason = ex is SandboxClosedException ? CaptureProblem.SandboxClosed : step switch { 0 => CaptureProblem.Starting, 3 => CaptureProblem.Reading, _ => CaptureProblem.Other };
            CaptureProblem.Log(Reason, ex);
            Step(step, StatusKind.Danger, ex.Message);
            Report(new(CaptureState.Problem));
            if (_chat != null) Activate();
            _close.Text = "Close";
            _close.Enabled = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) Session?.Dispose();
    }
}

/// <summary>The copy of IntunePrepTool.exe that opens in the Sandbox, in a folder with nothing else in it.</summary>
internal static class SandboxTool
{
    public static string Prepare(CancellationToken ct)
    {
        var exe = Environment.ProcessPath;
        if (exe == null || !File.Exists(exe) || File.Exists(Path.Combine(AppContext.BaseDirectory, "IntunePrepTool.dll")))
            throw new InvalidOperationException("Capture in the Sandbox needs the released IntunePrepTool.exe. A development build needs .NET, which is not part of the Sandbox.");
        var file = new FileInfo(exe);
        var root = Path.Combine(SandboxSession.DefaultRoot, "App");
        var folder = Path.Combine(root, $"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}");
        var target = Path.Combine(folder, "IntunePrepTool.exe");
        if (File.Exists(target) && new FileInfo(target).Length == file.Length) return folder;
        if (Directory.Exists(root))
            foreach (var old in Directory.GetDirectories(root))
                try { Directory.Delete(old, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the next time
        Directory.CreateDirectory(folder);
        ct.ThrowIfCancellationRequested();
        File.Copy(exe, target + ".tmp", true);
        File.Move(target + ".tmp", target, true);
        return folder;
    }
}
