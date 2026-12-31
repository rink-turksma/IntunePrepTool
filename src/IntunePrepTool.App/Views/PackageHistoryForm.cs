using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Library;

namespace IntunePrepTool.App.Views;

/// <summary>The rollouts of one package, as they were recorded in the library. Only shows: nothing is read from Intune.</summary>
internal sealed class PackageHistoryForm : DialogForm
{
    private const int Newest = 200;
    private readonly LibrarySnapshot _library;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly InfoBar _message = new() { Visible = false, Dock = DockStyle.Top };
    private readonly Label _state = Ui.Secondary("Reading…", S(560));
    private LibraryOperation[] _operations = [];

    internal readonly ActionTable Rollouts = new("Rollouts", ("When", 140), ("Version", 90), ("Tenant", 170), ("Zone", 140), ("For", 100), ("Result", 140), ("By", 160))
        { Dock = DockStyle.Fill, Margin = Padding.Empty };
    internal readonly TextBox Details = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Theme.Body,
        BackColor = Theme.Surface, ForeColor = Theme.Text, AccessibleName = "Details of the rollout"
    };
    internal bool Busy { get; private set; } = true;

    public PackageHistoryForm(LibraryLocation location, LibrarySnapshot library, LibraryEntry entry)
    {
        _library = library;
        Text = "History  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(980), S(620));
        MinimumSize = new Size(S(800), S(560));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var (type, size) in new[] { (SizeType.AutoSize, 0f), (SizeType.AutoSize, 0f), (SizeType.Percent, 55f), (SizeType.Percent, 45f), (SizeType.AutoSize, 0f) })
            layout.RowStyles.Add(new(type, size));
        Controls.Add(layout);
        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text($"History of {entry.Name}", Theme.Title, Theme.Text, S(900)).With(l => l.UseMnemonic = false));
        intro.Controls.Add(Ui.Secondary("Every rollout from this library: by whom, where and with which result. Changes that were made in Intune itself are not here.", S(900))
            .With(l => l.Margin = new Padding(0, S(4), 0, S(12))));
        layout.Controls.Add(intro, 0, 0);
        layout.Controls.Add(_message, 0, 1);
        var table = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(8)), Margin = new Padding(0, 0, 0, S(12)) };
        table.Controls.Add(Rollouts);
        layout.Controls.Add(table, 0, 2);
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(16), S(12), S(8), S(10)), Margin = Padding.Empty };
        card.Controls.Add(Details);
        layout.Controls.Add(card, 0, 3);
        var close = new ModernButton("Close") { DialogResult = DialogResult.OK };
        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, S(12), 0, 0) };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new(SizeType.AutoSize));
        footer.Controls.Add(_state.With(l => l.Anchor = AnchorStyles.Left), 0, 0);
        footer.Controls.Add(close, 1, 0);
        layout.Controls.Add(footer, 0, 4);
        CancelButton = close;
        Rollouts.RowPicked += ShowDetails;
        Load += async (_, _) => await ReadAsync(location, entry.PackageId);
    }

    private async Task ReadAsync(LibraryLocation location, Guid packageId)
    {
        try
        {
            var token = _lifetime.Token;
            var found = await Task.Run(() => LibraryRollout.Operations(location, packageId, Newest, token), token);
            if (IsDisposed) return;
            _operations = [.. found.Reverse()];
            Rollouts.Reload(_operations.Select(o => new[] { o.StartedUtc.ToLocalTime().ToString("g"), VersionOf(o), TenantOf(o), ZoneOf(o), o.Audience.ToString(), Result(o), o.User }), _operations.Length > 0 ? 0 : -1);
            _state.Text = _operations.Length == 0 ? "" : _operations.Length == Newest ? $"The newest {Newest} rollouts." : $"{_operations.Length} {(_operations.Length == 1 ? "rollout" : "rollouts")}.";
            if (_operations.Length == 0) _message.Show(StatusKind.Info, "Nothing was rolled out yet", "Choose Promote… for a version to give it to a zone.");
            ShowDetails();
        }
        catch (OperationCanceledException) { }
        catch (LibraryStorageException ex)
        {
            if (IsDisposed) return;
            _state.Text = "";
            _message.Show(StatusKind.Danger, "The history could not be read", ex.Message);
        }
        finally { Busy = false; }
        if (!IsDisposed) _message.Parent?.PerformLayout();
    }

    private string VersionOf(LibraryOperation o) => o.Version ?? _library.Versions.FirstOrDefault(v => v.VersionId == o.VersionId)?.Version ?? "Removed";
    private string TenantOf(LibraryOperation o) => _library.Tenants.FirstOrDefault(t => t.TenantId == o.TenantId)?.Name ?? o.Tenant ?? "Removed";
    private string ZoneOf(LibraryOperation o) => o.Zone ?? _library.Zones.FirstOrDefault(z => z.ZoneId == o.ZoneId)?.Name ?? "—";

    internal static string Result(LibraryOperation operation) => operation.State switch
    {
        RolloutState.Done => "Done", RolloutState.NothingChanged => "Nothing changed", RolloutState.Incomplete => "Not complete",
        _ => "Busy or interrupted"
    };

    private void ShowDetails()
    {
        if (Rollouts.Index < 0 || Rollouts.Index >= _operations.Length)
        {
            Details.Text = "";
            return;
        }
        var o = _operations[Rollouts.Index];
        var lines = new List<string> { $"{VersionOf(o)} to {o.Audience} in {TenantOf(o)}, by {o.User} on {o.Computer}" };
        void Part(string title, string[]? items)
        {
            if (items is not { Length: > 0 }) return;
            lines.AddRange(["", title, .. items.Select(i => "  •  " + i)]);
        }
        Part("What happened", o.Results);
        // Without an outcome nobody knows how far it got.
        if (o.State == RolloutState.Started) lines.AddRange(["", "There is no result yet. When nobody is busy with it, it was interrupted: use Promote… and Review to see what is left."]);
        if (o.State != RolloutState.Done) Part("The proposal", o.Steps);
        Details.Lines = [.. lines];
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested) _lifetime.Cancel();
        base.Dispose(disposing);
    }
}
