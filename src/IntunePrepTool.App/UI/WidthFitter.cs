using System.Runtime.CompilerServices;

namespace IntunePrepTool.App.UI;

/// <summary>
/// Narrows fixed-width fields and wrapping labels when a page has less room, for example a laptop at 150%
/// or a small window. They return to their own width as soon as there is room again.
/// </summary>
internal static class WidthFitter
{
    private sealed class Widths { public int Wanted; public int Set; }

    private static readonly ConditionalWeakTable<Control, Widths> Known = [];
    private static readonly ConditionalWeakTable<ColumnStyle, Widths> WantedColumns = [];

    /// <summary>Fits a section and everything in it into <paramref name="available"/> pixels.</summary>
    public static void Fit(Control control, int available)
    {
        if (available < S(120)) return; // not sized yet
        if (Current(control) is { } current)
        {
            var width = Math.Min(Wanted(control, current), Math.Max(S(120), available));
            Known.GetOrCreateValue(control).Set = width;
            if (width == current) return;
            if (control is Label label) label.MaximumSize = new Size(width, 0);
            else control.Width = width;
            return;
        }

        var inner = available - control.Padding.Horizontal;
        switch (control)
        {
            case TableLayoutPanel table when table.AutoSize:
                FitRow(table.Controls.Cast<Control>().ToArray(), inner, table);
                break;
            case FlowLayoutPanel { FlowDirection: FlowDirection.LeftToRight, WrapContents: false } row:
                FitRow(row.Controls.Cast<Control>().ToArray(), inner, null);
                break;
            case FlowLayoutPanel or Panel { AutoSize: true } when control is not (InputFrame or Card):
                foreach (Control child in control.Controls)
                    Fit(child, inner - child.Margin.Horizontal);
                break;
        }
    }

    private static void FitRow(Control[] children, int available, TableLayoutPanel? table)
    {
        if (children.Length == 0) return;
        // In a table every column is as wide as its widest cell; in a row every control is its own column.
        var columns = children.Select((c, i) => (Control: c, Column: ColumnOf(table, c, i)))
            .GroupBy(x => x.Column)
            .Select(g => (Index: g.Key, Controls: g.Select(x => x.Control).ToArray(), Width: ColumnWidth(table, g.Key, g.Select(x => x.Control))))
            .ToArray();
        var tooMuch = columns.Sum(c => c.Width) - available;
        var flexible = columns.Where(c => c.Controls.Any(CanShrink)).OrderByDescending(c => c.Width).FirstOrDefault().Controls;
        foreach (var column in columns)
        {
            var style = table is not null && column.Index < table.ColumnStyles.Count ? table.ColumnStyles[column.Index] : null;
            var isFixed = style is { SizeType: SizeType.Absolute };
            var width = column.Width;
            // Spare room also goes to the flexible column, so a label can get a longer text later on.
            if (ReferenceEquals(column.Controls, flexible) && (tooMuch > 0 || !isFixed))
                width = Math.Max(S(120), width - tooMuch);
            if (isFixed && (int)style!.Width != width) style.Width = width;
            foreach (var control in column.Controls)
                Fit(control, width - control.Margin.Horizontal);
        }
    }

    /// <summary>GetColumn gives -1 for controls that were added without a cell; the table fills those from left to right.</summary>
    private static int ColumnOf(TableLayoutPanel? table, Control control, int index)
    {
        if (table is null) return index;
        var column = table.GetColumn(control);
        return column >= 0 ? column : index % Math.Max(1, table.ColumnCount);
    }

    private static int ColumnWidth(TableLayoutPanel? table, int column, IEnumerable<Control> controls)
    {
        if (table is not null && column < table.ColumnStyles.Count && table.ColumnStyles[column] is { SizeType: SizeType.Absolute } style)
            return WantedColumns.GetValue(style, s => new Widths { Wanted = (int)s.Width }).Wanted;
        return controls.Max(c => Natural(c) + c.Margin.Horizontal);
    }

    /// <summary>The width a control takes when there is plenty of room.</summary>
    private static int Natural(Control control)
    {
        if (Current(control) is { } current)
        {
            var wanted = Wanted(control, current);
            return control is Label label ? Math.Min(wanted, TextRenderer.MeasureText(label.Text, label.Font).Width) : wanted;
        }
        var children = control.Controls.Cast<Control>().ToArray();
        return control switch
        {
            _ when children.Length == 0 || control is Card or InputFrame => control.AutoSize ? control.PreferredSize.Width : control.Width,
            TableLayoutPanel table => control.Padding.Horizontal + children.Select((c, i) => (Control: c, Column: ColumnOf(table, c, i)))
                .GroupBy(x => x.Column).Sum(g => ColumnWidth(table, g.Key, g.Select(x => x.Control))),
            FlowLayoutPanel { FlowDirection: FlowDirection.LeftToRight, WrapContents: false } => control.Padding.Horizontal + children.Sum(c => Natural(c) + c.Margin.Horizontal),
            FlowLayoutPanel or Panel { AutoSize: true } => control.Padding.Horizontal + children.Max(c => Natural(c) + c.Margin.Horizontal),
            _ => control.Width
        };
    }

    private static bool CanShrink(Control control) =>
        Current(control) is not null || (control is FlowLayoutPanel or TableLayoutPanel && control.Controls.Cast<Control>().Any(CanShrink));

    /// <summary>The adjustable width of a field or wrapping label; null for everything else.</summary>
    private static int? Current(Control control) => control switch
    {
        { Dock: not DockStyle.None } => null,
        Label { AutoSize: true, MaximumSize.Width: > 0 } label => label.MaximumSize.Width,
        InputFrame or ComboBox or ListBox or TextBoxBase or ActionTable => control.Width,
        _ => null
    };

    private static int Wanted(Control control, int current)
    {
        var known = Known.GetOrCreateValue(control);
        if (known.Set != current) known.Wanted = current; // new, or changed by the page itself
        return known.Wanted;
    }
}
