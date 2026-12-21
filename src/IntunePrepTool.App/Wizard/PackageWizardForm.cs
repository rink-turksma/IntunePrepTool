using System.ComponentModel;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.App.Wizard;

/// <summary>
/// "New package" wizard: 1. Context → 2. Components → 3. Details → 4. Summary.
/// All choices are stored in <see cref="PackageWizardState"/> (Core); this form only shows the steps.
/// </summary>
internal sealed class PackageWizardForm : DialogForm
{
    private readonly PackageWizardState _state = new();
    private readonly WizardStep[] _steps;
    private readonly StepRail _rail;
    private readonly Panel _stepHost = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(0, S(8), 0, 0) };
    private readonly Label _title = new() { AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Color.Transparent, Margin = Padding.Empty };
    private readonly Label _subtitle = new() { AutoSize = true, Font = Theme.Body, ForeColor = Theme.TextSecondary, BackColor = Color.Transparent, Margin = new Padding(1, S(4), 0, 0) };
    private readonly Label _error = new() { Dock = DockStyle.Fill, Font = Theme.Body, ForeColor = Theme.Danger, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, BackColor = Color.Transparent };
    private readonly ModernButton _back = new("Back", ButtonVariant.Secondary);
    private readonly ModernButton _next = new("Next", ButtonVariant.Primary, Icons.ChevronRight) { GlyphAfterText = true };
    private readonly ModernButton _cancel = new("Cancel", ButtonVariant.Subtle) { DialogResult = DialogResult.Cancel };
    private int _index;

    public PackageWizardForm(AppServices services)
    {
        _state.CustomerName = services.Session.CustomerName;

        _steps =
        [
            new ContextStep(),
            new ComponentsStep(),
            new DetailsStep(services.Customers.GetAll().Select(c => c.Name).ToList()),
            new SummaryStep()
        ];
        _rail = new StepRail(_steps.Select(s => (s.StepName, s.StepHint)).ToList());

        Text = "New package";
        Icon = Theme.AppIcon;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(S(1080), S(720));

        // Content: step header + step
        var header = Ui.Stack();
        header.Dock = DockStyle.Top;
        header.Controls.Add(_title);
        header.Controls.Add(_subtitle);
        var content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(S(40), S(32), S(40), S(12)) };
        content.Controls.Add(_stepHost);
        content.Controls.Add(header);

        // Footer
        _back.Click += (_, _) => Go(-1);
        _next.Click += (_, _) => Next();
        var buttons = Ui.Row();
        buttons.Dock = DockStyle.Right;
        buttons.Padding = new Padding(0, S(19), 0, 0);
        _cancel.Margin = new Padding(0, 0, S(8), 0);
        _back.Margin = new Padding(0, 0, S(8), 0);
        _next.Margin = Padding.Empty;
        buttons.Controls.AddRange([_cancel, _back, _next]);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = S(72), BackColor = Theme.Surface, Padding = new Padding(S(40), 0, S(32), 0) };
        footer.Paint += (_, e) => { using var pen = new Pen(Theme.Border); e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0); };
        footer.Controls.Add(_error);
        footer.Controls.Add(buttons);

        Controls.Add(content);
        Controls.Add(footer);
        Controls.Add(_rail);

        AcceptButton = _next;
        CancelButton = _cancel;

        ShowStep(0);
    }

    /// <summary>The created package, set when the wizard finishes.</summary>
    public PackageProject? Result { get; private set; }

    private bool IsLastStep => _index == _steps.Length - 1;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.StyleTitleBar(this, Theme.Surface, Theme.Text, Theme.Border);
    }

    private void Next()
    {
        var step = _steps[_index];
        step.SaveState(_state);
        var errors = step.Validate(_state);
        if (errors.Count > 0)
        {
            ShowError(errors[0]);
            return;
        }

        if (!IsLastStep)
        {
            ShowStep(_index + 1);
            return;
        }

        try
        {
            Result = _state.BuildProject();
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (InvalidOperationException ex)
        {
            ShowError(ex.Message);
        }
    }

    private void Go(int delta)
    {
        _steps[_index].SaveState(_state);
        ShowStep(Math.Clamp(_index + delta, 0, _steps.Length - 1));
    }

    private void ShowStep(int index)
    {
        _index = index;
        var step = _steps[index];

        _stepHost.SuspendLayout();
        _stepHost.Controls.Clear();
        step.Dock = DockStyle.Fill;
        _stepHost.Controls.Add(step);
        step.LoadState(_state);
        _stepHost.ResumeLayout();

        _title.Text = step.Title;
        _subtitle.Text = step.Subtitle;
        ShowError(null);
        _rail.Current = index;

        _back.Visible = index > 0;
        _next.Text = IsLastStep ? "Create package" : "Next";
        _next.Glyph = IsLastStep ? Icons.Check : Icons.ChevronRight;
        _next.GlyphAfterText = !IsLastStep;
        _next.Invalidate();
        step.FocusFirst();
    }

    private void ShowError(string? message) => _error.Text = message is null ? string.Empty : "⚠  " + message;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var step in _steps.Where(s => s.Parent is null))
                step.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>One page of the package wizard.</summary>
internal abstract class WizardStep : UserControl
{
    protected WizardStep()
    {
        BackColor = Theme.Surface;
        Font = Theme.Body;
    }

    /// <summary>Short name in the step rail on the left.</summary>
    public abstract string StepName { get; }

    /// <summary>One-line hint under the step name.</summary>
    public abstract string StepHint { get; }

    public abstract string Title { get; }
    public abstract string Subtitle { get; }

    /// <summary>Show the current state (called every time the step becomes visible).</summary>
    public abstract void LoadState(PackageWizardState state);

    /// <summary>Write the inputs back into the state (called on Next and Back).</summary>
    public abstract void SaveState(PackageWizardState state);

    /// <summary>Errors that block "Next"; empty when the step is complete.</summary>
    public virtual IReadOnlyList<string> Validate(PackageWizardState state) => [];

    public virtual void FocusFirst() { }
}

/// <summary>Vertical stepper on the left side of the wizard.</summary>
internal sealed class StepRail : Control
{
    private readonly IReadOnlyList<(string Name, string Hint)> _steps;
    private int _current;

    public StepRail(IReadOnlyList<(string Name, string Hint)> steps)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _steps = steps;
        Dock = DockStyle.Left;
        Width = S(270);
        BackColor = Theme.SurfaceSubtle;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Current
    {
        get => _current;
        set { _current = value; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        using (var border = new Pen(Theme.Border))
            g.DrawLine(border, Width - 1, 0, Width - 1, Height);

        Painting.DrawBrand(g, new Rectangle(S(30), S(32), S(32), S(32)));
        TextRenderer.DrawText(g, "New package", Theme.SectionTitle, new Point(S(70), S(32)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, $"Step {_current + 1} of {_steps.Count}", Theme.Caption, new Point(S(71), S(53)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        var top = S(112);
        var spacing = S(84);
        for (var i = 0; i < _steps.Count; i++)
        {
            var y = top + i * spacing;
            var circle = new Rectangle(S(32), y, S(30), S(30));

            if (i < _steps.Count - 1)
            {
                using var line = new Pen(i < _current ? Theme.Accent : Theme.Border, S(2f));
                g.DrawLine(line, circle.X + S(15), circle.Bottom + S(6), circle.X + S(15), y + spacing - S(6));
            }

            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (i < _current)
            {
                Icons.DrawInCircle(g, Icons.Check, circle, Theme.Accent, Color.White, 9f);
            }
            else if (i == _current)
            {
                using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, circle);
                using (var ring = new Pen(Theme.Accent, S(2f))) g.DrawEllipse(ring, Rectangle.Inflate(circle, -1, -1));
                TextRenderer.DrawText(g, (i + 1).ToString(), Theme.BodyStrong, circle, Theme.Accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else
            {
                using (var fill = new SolidBrush(Theme.Surface)) g.FillEllipse(fill, circle);
                using (var ring = new Pen(Theme.BorderStrong, S(1.5f))) g.DrawEllipse(ring, Rectangle.Inflate(circle, -1, -1));
                TextRenderer.DrawText(g, (i + 1).ToString(), Theme.Body, circle, Theme.TextTertiary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            var nameColor = i == _current ? Theme.Text : i < _current ? Theme.TextSecondary : Theme.TextTertiary;
            TextRenderer.DrawText(g, _steps[i].Name, i == _current ? Theme.BodyStrong : Theme.Body, new Point(S(78), y + S(2)), nameColor, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, _steps[i].Hint, Theme.Caption, new Rectangle(S(78), y + S(22), Width - S(96), S(36)), Theme.TextTertiary,
                TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }
}
