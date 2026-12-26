using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>
/// The changes of assignments that an AI client asks for, compared with what Intune has now. Nothing is written before the
/// user chooses Save, and only once.
/// </summary>
internal sealed class ProposedAssignmentsForm : DialogForm
{
    private readonly AppServices _services;
    private readonly AssignmentRequest _request;
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false, Font = Theme.Body, SelectionMode = SelectionMode.None,
        BackColor = Theme.Surface, ForeColor = Theme.Text, ItemHeight = S(28), DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Changes"
    };
    private readonly Label _app = Ui.Secondary("", S(760));
    private readonly Label _state = Ui.Caption(string.Empty, S(760));
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Fill };
    private readonly ModernButton _edit = new("Edit…", ButtonVariant.Secondary);
    private readonly ModernButton _save = new("Save in Intune", ButtonVariant.Primary, Icons.Check);
    private readonly ModernButton _close = new("Close");
    private IntuneDirectory? _directory;
    private IReadOnlyList<AssignmentFilter> _filters = [];
    private string? _filterProblem;
    private IReadOnlyList<AppAssignment> _loaded = [], _wanted = [];
    private bool _problems, _finished;
    private CancellationTokenSource? _cts;

    public AssignmentOutcome Outcome { get; private set; } = new(AssignmentOutcome.NotSaved);

    /// <summary>The certificate sign-in of the tenant. Replaced in the window test.</summary>
    internal Func<Tenant, CancellationToken, Task<string>> SignIn;

    internal bool Busy => _cts is not null;
    internal ModernButton SaveButton => _save;
    internal IReadOnlyList<string> Lines => [.. _list.Items.Cast<string>()];

    public ProposedAssignmentsForm(AppServices services, AssignmentRequest request)
    {
        (_services, _request) = (services, request);
        SignIn = (tenant, ct) => new TenantConnection(services.Http).AcquireTokenAsync(tenant, ct);
        Text = "Change assignments  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = MinimizeBox = true;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(820), S(560));
        MinimumSize = new Size(S(680), S(440));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 5; i++) layout.RowStyles.Add(new RowStyle(i == 1 ? SizeType.Percent : SizeType.AutoSize, 100));
        Controls.Add(layout);
        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text("Change assignments in Intune", Theme.Title));
        intro.Controls.Add(Ui.Secondary("An AI client asks for these changes. Assignments that are not mentioned stay as they are. Nothing changes before you choose Save.", S(760))
            .With(l => l.Margin = new Padding(0, S(4), 0, S(6))));
        intro.Controls.Add(_app.With(l => { l.Font = Theme.BodyStrong; l.ForeColor = Theme.Text; l.Margin = new Padding(0, 0, 0, S(10)); }));
        layout.Controls.Add(intro, 0, 0);
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(6)) };
        card.Controls.Add(_list);
        layout.Controls.Add(card, 0, 1);
        layout.Controls.Add(_state.With(l => l.Margin = new Padding(0, S(4), 0, S(4))), 0, 2);
        layout.Controls.Add(_message, 0, 3);
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(8), 0, 0) };
        footer.Controls.Add(_close);
        footer.Controls.Add(_save.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        footer.Controls.Add(_edit.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        layout.Controls.Add(footer, 0, 4);
        _app.Text = $"{request.AppName}  ·  {request.Tenant}";

        _list.DrawItem += (_, e) =>
        {
            using var back = new SolidBrush(Theme.Surface);
            e.Graphics.FillRectangle(back, e.Bounds);
            if (e.Index < 0) return;
            var line = (string)_list.Items[e.Index];
            TextRenderer.DrawText(e.Graphics, line, Theme.Body, Rectangle.Inflate(e.Bounds, -S(8), 0), line.StartsWith("Remove", StringComparison.Ordinal) ? Theme.Danger : Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        };
        _edit.Click += (_, _) => Edit();
        _save.Click += async (_, _) => await SaveAsync();
        _close.Click += (_, _) => { if (_cts is not null) _cts.Cancel(); else Close(); };
        FormClosing += (_, e) =>
        {
            if (_cts is null || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            _cts.Cancel();
        };
        Shown += async (_, _) =>
        {
            // Opened by a program in the background: show it in front.
            TopMost = true;
            Activate();
            TopMost = false;
            await LoadAsync();
        };
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var ready = _cts is null && !_finished && _directory is not null;
        _edit.Enabled = ready;
        _save.Enabled = ready && !_problems && _list.Items.Count > 0;
        _close.Text = _cts is null ? "Close" : "Cancel";
    }

    private async Task LoadAsync()
    {
        if (_services.Tenants.Find(_request.Tenant) is not { } tenant)
        {
            _message.Show(StatusKind.Warning, "Unknown tenant", $"{_request.Tenant} is not on the Tenants page any more.");
            return;
        }
        await RunAsync("The assignments could not be read", async ct =>
        {
            _state.Text = "Reading the current assignments…";
            var token = await SignIn(tenant, ct);
            var app = (await new IntuneUploader(_services.Http, token).ListWin32AppsAsync(ct)).FirstOrDefault(a => a.Id == _request.AppId)
                ?? throw new InvalidDataException("The app is not in this tenant any more.");
            _app.Text = $"{app}  ·  {tenant.Name}";
            var directory = new IntuneDirectory(_services.Http, token);
            try { _filters = await directory.ListWindowsFiltersAsync(ct); }
            catch (GraphException ex) { _filterProblem = "Device filters could not be read: " + ex.Message; }
            _loaded = await directory.ReadAssignmentsAsync(app.Id, _filters, ct);
            var (wanted, problems) = await AssignmentProposal.ApplyAsync(_loaded, _request.Changes, directory, _filters, ct);
            _directory = directory;
            _problems = problems.Count > 0;
            Fill(wanted);
            if (_problems)
                _message.Show(StatusKind.Warning, "Not everything can be done as asked", string.Join(Environment.NewLine, problems) + Environment.NewLine + "Choose Edit to set the assignments yourself, or close this window.");
            else if (_list.Items.Count == 0)
            {
                Outcome = new(AssignmentOutcome.Same);
                _message.Show(StatusKind.Info, "Nothing to change", "Intune has these assignments already.");
            }
        });
    }

    private void Fill(IReadOnlyList<AppAssignment> wanted)
    {
        _wanted = wanted;
        _list.Items.Clear();
        foreach (var line in AssignmentProposal.Differences(_loaded, wanted)) _list.Items.Add(line);
        var stay = wanted.Count(a => a is { Source: not null, Edited: false });
        _state.Text = $"{stay} assignment(s) stay as they are." + (wanted.Count == 0 && _loaded.Count > 0 ? " The app is then no longer assigned to anyone." : "");
    }

    private void Edit()
    {
        if (_directory is null) return;
        using var editor = new AssignmentsForm(_request.AppName, _request.Tenant, _wanted, _directory, _filters, _filterProblem, inIntune: true);
        if (editor.ShowDialog(this) != DialogResult.OK) return;
        _message.Visible = _problems = false;
        Outcome = new(AssignmentOutcome.NotSaved, Edited: true);
        Fill(editor.Result);
        UpdateButtons();
    }

    private async Task SaveAsync()
    {
        if (_cts is not null || _directory is not { } directory) return;
        _message.Visible = false;
        var lines = Lines;
        await RunAsync("The assignments could not be saved", async ct =>
        {
            var result = await directory.SaveAssignmentsAsync(_request.AppId, _loaded, _wanted, new Progress<string>(line => _state.Text = line), ct);
            _finished = true; // one approval, one change
            var untouched = !result.Success && result.Error?.StartsWith("Nothing was changed", StringComparison.Ordinal) == true;
            Outcome = new(result.Success ? AssignmentOutcome.Saved : untouched ? AssignmentOutcome.NotSaved : AssignmentOutcome.Unconfirmed,
                result.Success && !Outcome.Edited ? lines : null, Outcome.Edited);
            _message.Show(result.Success ? StatusKind.Success : StatusKind.Danger, result.Success ? "Saved and confirmed in Intune" : untouched ? "Nothing was changed" : "Not everything is confirmed",
                result.Success ? $"The app has {_wanted.Count} assignment(s) now." : string.Join(Environment.NewLine, new[] { result.Error }.Concat(result.Lines.Where(l => !l.StartsWith("OK", StringComparison.Ordinal)))));
        }, writes: true);
    }

    private async Task RunAsync(string failure, Func<CancellationToken, Task> work, bool writes = false)
    {
        using var cts = _cts = new CancellationTokenSource();
        UpdateButtons();
        try { await work(cts.Token); }
        catch (Exception ex) when (ex is GraphException or Microsoft.Identity.Client.MsalException or InvalidOperationException or InvalidDataException
                                       or HttpRequestException or OperationCanceledException or IOException or System.Security.Cryptography.CryptographicException)
        {
            if (writes)
            {
                // Intune can have received the list.
                _finished = true;
                Outcome = new(AssignmentOutcome.Unconfirmed, Edited: Outcome.Edited);
            }
            _state.Text = "";
            _message.Show(cts.IsCancellationRequested ? StatusKind.Info : StatusKind.Danger, cts.IsCancellationRequested ? "Cancelled" : failure,
                writes ? "Check the assignments in Intune." : cts.IsCancellationRequested ? "Close this window. Nothing was changed." : ex.Message);
        }
        finally
        {
            _cts = null;
            if (!IsDisposed) UpdateButtons();
        }
    }
}
