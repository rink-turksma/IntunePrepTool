namespace IntunePrepTool.App.UI;

/// <summary>Read-only overview. One set of bound fields edits the selected action below the table.</summary>
internal sealed class ActionTable : DataGridView
{
    private bool _loading;
    public event Action? RowPicked;
    public int Index => CurrentCell?.RowIndex ?? -1;

    public ActionTable(string name, params (string Title, int Width)[] columns)
    {
        AccessibleName = name;
        Size = new Size(S(780), S(185));
        DoubleBuffered = true;
        ReadOnly = true;
        MultiSelect = RowHeadersVisible = AllowUserToAddRows = AllowUserToDeleteRows = AllowUserToResizeRows = false;
        SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        BackgroundColor = Theme.Surface;
        GridColor = Theme.BorderStrong;
        BorderStyle = BorderStyle.None;
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        EnableHeadersVisualStyles = false;
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        ColumnHeadersHeight = S(32);
        ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Font = Theme.CaptionStrong,
            SelectionBackColor = Theme.SurfaceSubtle, SelectionForeColor = Theme.Text,
            Padding = new Padding(S(3), 0, 0, 0), WrapMode = DataGridViewTriState.False
        };
        DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Theme.Surface, ForeColor = Theme.Text, Font = Theme.Body,
            SelectionBackColor = Theme.AccentSubtle, SelectionForeColor = Theme.Accent,
            Padding = new Padding(S(3), 0, 0, 0)
        };
        RowTemplate.Height = S(29);
        foreach (var (title, width) in columns)
            Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = title, MinimumWidth = S(Math.Min(width, 70)), FillWeight = width,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        CurrentCellChanged += (_, _) => { if (!_loading && Index >= 0) RowPicked?.Invoke(); };
    }

    public void Reload(IEnumerable<string[]> rows, int selected)
    {
        _loading = true;
        SuspendLayout();
        try
        {
            Rows.Clear();
            foreach (var cells in rows) Rows.Add(cells);
            Height = ColumnHeadersHeight + Math.Clamp(Rows.Count, 2, 6) * RowTemplate.Height + S(4);
            if (Rows.Count > 0) CurrentCell = Rows[Math.Clamp(selected, 0, Rows.Count - 1)].Cells[0];
        }
        finally { ResumeLayout(); _loading = false; }
    }

    public void UpdateCurrent(string[] cells)
    {
        if (Index >= 0) Rows[Index].SetValues(cells);
    }
}
