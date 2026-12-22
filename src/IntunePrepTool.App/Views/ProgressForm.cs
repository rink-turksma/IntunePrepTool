using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Embedded build progress. Successful builds return to the editor automatically.
/// </summary>
internal sealed class ProgressForm : UserControl
{
    private readonly Func<IProgress<string>, CancellationToken, Task<string>> _work;
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Mono,
        BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Dock = DockStyle.Fill, WordWrap = true, AccessibleName = "Progress"
    };
    private readonly Label _state = Ui.Text("Working…", Theme.BodyStrong);
    private readonly ModernButton _button = new("Cancel");
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Succeeded { get; private set; }
    public string? ResultText { get; private set; }

    public ProgressForm(string title, string heading, Func<IProgress<string>, CancellationToken, Task<string>> work)
    {
        _work = work;
        Text = $"{title}  ·  IntunePrepTool";
        Dock = DockStyle.Fill;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Padding = new Padding(S(22), S(16), S(22), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(Ui.Text(heading, Theme.Title, Theme.Text, S(840)).With(l => l.Margin = new Padding(0, 0, 0, S(12))), 0, 0);
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(14), S(10), S(14), S(10)) };
        card.Controls.Add(_log);
        layout.Controls.Add(card, 0, 1);
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, S(12), 0, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _state.Anchor = AnchorStyles.Left;
        footer.Controls.Add(_state, 0, 0);
        footer.Controls.Add(_button, 1, 0);
        layout.Controls.Add(footer, 0, 2);
        Controls.Add(layout);

        _button.Click += (_, _) =>
        {
            if (ResultText == null)
            {
                _cts.Cancel();
                _button.Enabled = false;
                _state.Text = "Cancelling…";
                _ = ExplainDelayAsync();
            }
            else _dismissed.TrySetResult();
        };
    }

    private async Task ExplainDelayAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (!IsDisposed && ResultText == null) _state.Text = "Cancelling… still waiting for the network, up to a minute.";
    }

    private void Append(string line)
    {
        if (IsDisposed) return;
        _log.AppendText($"{DateTime.Now:T}  {line}{Environment.NewLine}");
    }

    public async Task RunAsync()
    {
        try
        {
            ResultText = await _work(new Progress<string>(Append), _cts.Token);
            Succeeded = true;
            _state.ForeColor = Theme.Success;
        }
        catch (OperationCanceledException)
        {
            ResultText = "Cancelled.";
            _state.ForeColor = Theme.TextSecondary;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            Append("ERROR: " + ex.Message);
            ResultText = ex.Message;
            _state.ForeColor = Theme.Danger;
        }
        finally
        {
            _state.Text = ResultText ?? string.Empty;
            Append(ResultText ?? "Done.");
            _button.Text = "Close";
            _button.Enabled = true;
        }
        if (!Succeeded && !_cts.IsCancellationRequested) await _dismissed.Task;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cts.Dispose();
        base.Dispose(disposing);
    }
}
