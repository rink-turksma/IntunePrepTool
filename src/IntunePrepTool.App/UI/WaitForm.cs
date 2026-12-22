using IntunePrepTool.Core.Building;

namespace IntunePrepTool.App.UI;

/// <summary>
/// Runs a short file operation in the background and returns its result. When it takes longer, for instance because
/// a share doesn't answer, a small window with Cancel appears instead of a frozen application.
/// </summary>
internal sealed class WaitForm : DialogForm
{
    private const int PatienceMilliseconds = 400;
    private readonly Task _work;
    private readonly CancellationTokenSource _stop;
    private readonly Label _state;
    private readonly ModernButton _cancel = new("Cancel");

    /// <exception cref="OperationCanceledException">The user chose Cancel.</exception>
    public static T Run<T>(IWin32Window? owner, string text, Func<T> work)
    {
        using var stop = new CancellationTokenSource();
        var task = Task.Factory.StartNew(() => BlockingIo.Run(work, stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (Task.WaitAny([task], PatienceMilliseconds) < 0)
        {
            using var form = new WaitForm(text, task, stop);
            form.ShowDialog(owner);
        }
        return task.GetAwaiter().GetResult();
    }

    public static void Run(IWin32Window? owner, string text, Action work) =>
        Run<object?>(owner, text, () => { work(); return null; });

    private WaitForm(string text, Task work, CancellationTokenSource stop)
    {
        _work = work;
        _stop = stop;
        Text = "IntunePrepTool";
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = ShowIcon = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(S(460), S(150));

        var stack = Ui.Stack();
        stack.Location = new Point(S(24), S(20));
        stack.Controls.Add(Ui.Text(text, Theme.BodyStrong, Theme.Text, S(410)));
        _state = Ui.Caption("Waiting for the location to answer. A slow network or VPN can take a while.", S(410));
        stack.Controls.Add(_state);
        Controls.Add(stack);
        _cancel.Location = new Point(ClientSize.Width - _cancel.Width - S(24), ClientSize.Height - _cancel.Height - S(18));
        _cancel.Click += (_, _) => Stop();
        Controls.Add(_cancel);
        CancelButton = _cancel;
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await Task.WhenAny(_work);
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The window stays until the work has really ended, so nothing changes files behind the user's back.
        if (!_work.IsCompleted)
        {
            e.Cancel = true;
            Stop();
        }
        base.OnFormClosing(e);
    }

    private void Stop()
    {
        _cancel.Enabled = false;
        _state.Text = "Cancelling…";
        _stop.Cancel();
    }
}
