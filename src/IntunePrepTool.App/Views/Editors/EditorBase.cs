using IntunePrepTool.App.UI;
using IntunePrepTool.App.Shell;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views.Editors;

/// <summary>
/// Base for the right-hand side of the package editor. Editors write straight into the model
/// and call <see cref="PackageProject.MarkDirty"/>; the editor view refreshes list and validation.
/// </summary>
internal abstract class EditorBase : UserControl
{
    private readonly FlowLayoutPanel _stack = Ui.Stack();
    private Panel? _statusHost;
    private Func<IEnumerable<ValidationIssue>>? _statusSource;
    private ValidationIssue[]? _lastIssues;
    private Action? _refreshName;
    private bool _fitting;

    protected async Task<string?> PrepareSourcesAsync(PackageProject project, PackageComponent component)
    {
        if (FindForm() is not IShell shell) return PackageSources.Prepare(project, component);
        string? folder = null;
        using var form = new ProgressForm("Package directory", "Preparing package sources", async (progress, token) =>
        {
            progress.Report("Checking the source directory and copying files…");
            folder = await PackageSources.PrepareAsync(project, component, token, progress);
            return "Package directory ready.";
        });
        await shell.RunBuildAsync(form);
        if (!form.Succeeded) shell.SetStatus(form.ResultText ?? "Import stopped.");
        return folder;
    }

    protected EditorBase()
    {
        Dock = DockStyle.Fill;
        AutoScroll = true;
        BackColor = Theme.Surface;
        Font = Theme.Body;
        Padding = new Padding(S(28), S(24), S(20), S(24));
        _stack.Location = new Point(Padding.Left, Padding.Top);
        Controls.Add(_stack);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        // Leave room for the vertical scroll bar, so the fields don't change width when it appears.
        if (!_fitting && _stack is not null)
        {
            _fitting = true;
            try { WidthFitter.Fit(_stack, Width - Padding.Horizontal - SystemInformation.VerticalScrollBarWidth); }
            finally { _fitting = false; }
        }
        base.OnLayout(e);
    }

    protected static readonly int FieldWidth = S(460);

    protected static Control Arguments(string label, string value, Action<string> setter, PackageProject project, string hint, Action? onEdit = null)
    {
        var input = BoundTextBox(value, setter, project, multiline: true);
        var box = input.Controls.OfType<TextBox>().Single();
        box.AccessibleName = label;
        if (onEdit != null) box.TextChanged += (_, _) => onEdit();
        box.MaxLength = 0;
        box.WordWrap = true;
        box.ScrollBars = ScrollBars.Vertical;
        input.Height = S(100);
        return Ui.Field(label, input, hint + " Line breaks become spaces.", S(540));
    }

    protected void AddSection(Control control) => _stack.Controls.Add(control);

    protected void AddActionName(PackageComponent component, PackageProject project)
    {
        var input = InputFrame.ForText(out var box, component.DisplayName, component.AutomaticTitle);
        box.AccessibleName = "Action name (optional)";
        box.TextChanged += (_, _) => { component.DisplayName = box.Text; project.MarkDirty(); };
        _refreshName = () => box.PlaceholderText = component.AutomaticTitle;
        AddSection(Field("Action name (optional)", input));
    }

    /// <summary>Kept for readability in subclasses: sections are placed as they are added.</summary>
    protected void LayoutSections() => PerformLayout();

    /// <summary>Header for a component: the pill names its app, with the bitness when the package has both.</summary>
    protected Control Header(string glyph, string title, string subtitle, PackageComponent component, PackageProject project) =>
        Header(glyph, title, subtitle, Theme.ContextColor(component.Context), Theme.ContextSubtle(component.Context), component.Context,
            project.ShowArchitecture ? component.Architecture : null, component.Target.Suffix);

    protected Control Header(string glyph, string title, string subtitle, Color fore, Color back, InstallContext? context = null,
        PackageArchitecture? architecture = null, string suffix = "")
    {
        var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(8)) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(64)));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var icon = new Panel { Size = new Size(S(48), S(48)), BackColor = Color.Transparent, Margin = new Padding(0, S(2), 0, 0) };
        icon.Paint += (_, e) => Icons.DrawInCircle(e.Graphics, glyph, new Rectangle(0, 0, S(47), S(47)), back, fore, 15f);

        var text = Ui.Stack();
        var titleRow = Ui.Row();
        titleRow.Controls.Add(Ui.Text(title, Theme.Title).With(l => l.Margin = new Padding(0, 0, S(10), 0)));
        if (context is { } c)
            titleRow.Controls.Add(new Pill().With(p =>
            {
                var label = architecture is { } a ? $"{c.DisplayName()} app · {a.DisplayName()}" : $"{c.DisplayName()} app";
                p.Set(label + suffix, Theme.ContextColor(c), Theme.ContextSubtle(c), Icons.For(c));
                p.Margin = new Padding(0, S(10), 0, 0);
            }));
        text.Controls.Add(titleRow);
        text.Controls.Add(Ui.Secondary(subtitle, S(620)));

        row.Controls.Add(icon, 0, 0);
        row.Controls.Add(text, 1, 0);
        return row;
    }

    protected static Control SubHeading(string text) => Ui.Section(text).With(l => l.Margin = new Padding(0, S(22), 0, S(8)));

    protected static Control Paragraph(string text, Color? color = null, Font? font = null) =>
        Ui.Text(text, font ?? Theme.Body, color ?? Theme.TextSecondary, S(640));

    protected static Control Field(string label, Control input, string? hint = null) => Ui.Field(label, input, hint, FieldWidth);

    /// <summary>A text input bound to a string property. Changes mark the project dirty.</summary>
    protected static InputFrame BoundTextBox(string value, Action<string> setter, PackageProject project, bool multiline = false, string? placeholder = null)
    {
        var frame = InputFrame.ForText(out var box, value, placeholder, multiline);
        box.TextChanged += (_, _) =>
        {
            setter(box.Text);
            project.MarkDirty();
        };
        return frame;
    }

    /// <summary>Adds a validation list that is refreshed live via <see cref="RefreshStatus"/>.</summary>
    protected void AddStatusSection(Func<IEnumerable<ValidationIssue>> source)
    {
        _statusSource = source;
        _lastIssues = null;
        _statusHost = new Panel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent, Margin = new Padding(0, S(8), 0, 0), MinimumSize = new Size(S(200), 0) };
        AddSection(_statusHost);
        RefreshStatus();
    }

    /// <summary>Called by the package editor after every change.</summary>
    public void RefreshStatus()
    {
        _refreshName?.Invoke();
        if (_statusHost is null || _statusSource is null) return;
        var issues = _statusSource().ToArray();
        if (_lastIssues is not null && issues.SequenceEqual(_lastIssues)) return;
        _lastIssues = issues;
        _statusHost.SuspendLayout();
        foreach (var c in _statusHost.Controls.Cast<Control>().ToList()) c.Dispose();
        _statusHost.Controls.Clear();
        var list = IssueList(issues);
        _statusHost.Controls.Add(list);
        _statusHost.ResumeLayout();
    }

    private static Control IssueList(IEnumerable<ValidationIssue> issues)
    {
        var list = issues.ToList();
        var panel = Ui.Stack();

        if (list.Count == 0)
        {
            panel.Controls.Add(StatusLine(StatusKind.Success, "Ready — nothing left to configure here."));
            return panel;
        }

        foreach (var issue in list.OrderByDescending(i => i.Severity))
            panel.Controls.Add(StatusLine(issue.Severity == ValidationSeverity.Error ? StatusKind.Danger : StatusKind.Warning, issue.Message));
        return panel;
    }

    private static Control StatusLine(StatusKind kind, string text)
    {
        var row = Ui.Row(S(4));
        row.Controls.Add(new StatusIcon(S(18)) { Kind = kind, Margin = new Padding(0, 1, S(8), 0) });
        row.Controls.Add(Ui.Text(text, Theme.Body, kind == StatusKind.Success ? Theme.Success : Theme.Text, S(600)).With(l => l.Margin = new Padding(0, 1, 0, 0)));
        return row;
    }
}
