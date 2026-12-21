using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Choose the tenant apps a new Win32 app supersedes: tick any number of apps, each with its own type
/// (Update keeps the old app installed and upgrades over it; Replace uninstalls the old app first).
/// </summary>
internal sealed class SupersedencePickerForm : DialogForm
{
    private const string UpdateText = "Update";
    private const string ReplaceText = "Replace (uninstall old)";

    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        BorderStyle = BorderStyle.None, BackgroundColor = Theme.Surface, GridColor = Theme.Border, EditMode = DataGridViewEditMode.EditOnEnter,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, EnableHeadersVisualStyles = false, ColumnHeadersHeight = S(34),
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing, AccessibleName = "Tenant apps"
    };
    private readonly TextBox _search;
    private readonly Label _count = Ui.Caption(string.Empty, S(400));
    private readonly Dictionary<string, (bool Chosen, bool Replace)> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<TenantApp> _apps;

    public IReadOnlyList<Supersedence> Result { get; private set; } = [];

    public SupersedencePickerForm(string appName, IReadOnlyList<TenantApp> apps, IReadOnlyList<Supersedence> current, string? ownAppId)
    {
        _apps = apps.Where(a => a.Id != ownAppId).ToList();
        foreach (var item in current) _state[item.AppId] = (true, item.Replace);
        Text = "Supersedence  ·  IntunePrepTool";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        Font = Theme.Body;
        BackColor = Theme.Canvas;
        Icon = Theme.AppIcon;
        ClientSize = new Size(S(900), S(640));
        MinimumSize = new Size(S(700), S(480));
        Padding = new Padding(S(24), S(18), S(24), S(16));

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var intro = Ui.Stack();
        intro.Controls.Add(Ui.Text($"Apps superseded by {appName}", Theme.Title));
        intro.Controls.Add(Ui.Secondary("Tick the apps in the tenant that this app supersedes. Replace (default) lets Intune uninstall the old app first; " +
                                        "Update installs over the old app.", S(840)).With(l => l.Margin = new Padding(0, S(4), 0, S(10))));
        layout.Controls.Add(intro, 0, 0);

        var searchFrame = InputFrame.ForText(out _search, placeholder: "Search by name or publisher");
        searchFrame.Width = S(420);
        var top = Ui.Row(S(8));
        top.Controls.Add(searchFrame);
        top.Controls.Add(_count.With(l => { l.Margin = new Padding(S(14), S(10), 0, 0); }));
        layout.Controls.Add(top, 0, 1);

        _grid.DefaultCellStyle.BackColor = Theme.Surface;
        _grid.DefaultCellStyle.ForeColor = Theme.Text;
        _grid.DefaultCellStyle.SelectionBackColor = Theme.AccentSubtle;
        _grid.DefaultCellStyle.SelectionForeColor = Theme.Text;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.SurfaceSubtle;
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.TextSecondary;
        _grid.ColumnHeadersDefaultCellStyle.Font = Theme.Caption;
        _grid.RowTemplate.Height = S(30);
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "chosen", HeaderText = "", FillWeight = 8, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = S(44) });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "App", ReadOnly = true, FillWeight = 46 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "version", HeaderText = "Version", ReadOnly = true, FillWeight = 14 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "publisher", HeaderText = "Publisher", ReadOnly = true, FillWeight = 20 });
        var type = new DataGridViewComboBoxColumn { Name = "type", HeaderText = "Type", FillWeight = 22, FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox };
        type.Items.AddRange(UpdateText, ReplaceText);
        _grid.Columns.Add(type);
        var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(1) };
        card.Controls.Add(_grid);
        layout.Controls.Add(card, 0, 2);

        var ok = new ModernButton("Apply", ButtonVariant.Primary);
        var cancel = new ModernButton("Cancel");
        var clear = new ModernButton("Clear all");
        var footer = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, S(12), 0, 0) };
        footer.Controls.Add(cancel);
        footer.Controls.Add(ok.With(b => b.Margin = new Padding(0, 0, S(8), 0)));
        footer.Controls.Add(clear.With(b => b.Margin = new Padding(0, 0, S(24), 0)));
        layout.Controls.Add(footer, 0, 3);

        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex < 0 || _grid.Rows[e.RowIndex].Tag is not TenantApp app) return;
            var row = _grid.Rows[e.RowIndex];
            var chosen = row.Cells["chosen"].Value is true;
            // Choosing a type ticks the app too.
            if (e.ColumnIndex == type.Index && !chosen) { row.Cells["chosen"].Value = true; return; }
            _state[app.Id] = (chosen, !Equals(row.Cells["type"].Value, UpdateText));
            UpdateCount();
        };
        _grid.DataError += (_, e) => e.ThrowException = false;
        _search.TextChanged += (_, _) => Fill();
        clear.Click += (_, _) => { _state.Clear(); Fill(); };
        ok.Click += (_, _) =>
        {
            _grid.EndEdit();
            Result = _apps.Where(a => _state.TryGetValue(a.Id, out var s) && s.Chosen)
                .Select(a => new Supersedence(a.Id, a.ToString(), _state[a.Id].Replace)).ToList();
            DialogResult = DialogResult.OK;
        };
        cancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => _search.Focus();
        Fill();
    }

    private void Fill()
    {
        var filter = _search.Text.Trim();
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        // Chosen apps first, so they stay visible while searching for more.
        foreach (var app in _apps
                     .Where(a => filter.Length == 0 || a.DisplayName.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
                                 || (a.Publisher?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false)
                                 || (_state.TryGetValue(a.Id, out var s) && s.Chosen))
                     .OrderByDescending(a => _state.TryGetValue(a.Id, out var s) && s.Chosen))
        {
            // Replace is the default type for a newly ticked app.
            var state = _state.TryGetValue(app.Id, out var known) ? known : (Chosen: false, Replace: true);
            var index = _grid.Rows.Add(state.Chosen, app.DisplayName, app.Version ?? string.Empty, app.Publisher ?? string.Empty, state.Replace ? ReplaceText : UpdateText);
            _grid.Rows[index].Tag = app;
        }
        _grid.ResumeLayout();
        UpdateCount();
    }

    private void UpdateCount()
    {
        var chosen = _state.Count(s => s.Value.Chosen);
        _count.Text = $"{chosen} selected  ·  {_apps.Count} Win32 app(s) in the tenant";
    }
}
