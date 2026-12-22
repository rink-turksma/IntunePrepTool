using IntunePrepTool.Core.Building;

namespace IntunePrepTool.App.UI;

/// <summary>
/// Runs a short file operation in the background and returns its result. When it takes longer, for instance because
/// a share doesn't answer, a small window with Cancel appears instead of a frozen application.
/// </summary>
internal sealed class WaitForm : DialogForm
{
    private const int PatienceMilliseconds = 400;
    private static readonly TimeSpan AbandonAfter = TimeSpan.FromSeconds(2);
    private readonly Task _work;
    private bool _abandoned;
    private readonly CancellationTokenSource _stop;
    private readonly Label _state;
    private readonly ModernButton _cancel = new("Cancel");

    /// <param name="work">Only reading, or writing that checks the token before it replaces something: after Cancel
    /// a call that Windows can't abort may still end in the background.</param>
    /// <exception cref="OperationCanceledException">The user chose Cancel.</exception>
    public static T Run<T>(IWin32Window? owner, string text, Func<CancellationToken, T> work)
    {
        var stop = new CancellationTokenSource();
        var task = Task.Factory.StartNew(() => BlockingIo.Run(() => work(stop.Token), stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (Task.WaitAny([task], PatienceMilliseconds) < 0)
        {
            using var form = new WaitForm(text, task, stop);
            form.ShowDialog(owner);
            if (form._abandoned && !task.IsCompleted) throw new OperationCanceledException("Cancelled.");
        }
        return task.GetAwaiter().GetResult();
    }

    public static void Run(IWin32Window? owner, string text, Action<CancellationToken> work) =>
        Run<object?>(owner, text, token => { work(token); return null; });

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
        if (!_work.IsCompleted && !_abandoned)
        {
            e.Cancel = true;
            Stop();
        }
        base.OnFormClosing(e);
    }

    private async void Stop()
    {
        if (!_cancel.Enabled) return;
        _cancel.Enabled = false;
        _state.Text = "Cancelling…";
        _stop.Cancel();
        // Usually this ends at once. Connecting to a server that is gone can't be aborted: don't wait for that.
        if (await Task.WhenAny(_work, Task.Delay(AbandonAfter)) == _work || IsDisposed) return;
        _abandoned = true;
        Close();
    }
}
