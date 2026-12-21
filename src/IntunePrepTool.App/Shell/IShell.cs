using IntunePrepTool.App.Commands;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Shell;

/// <summary>What screens and controllers may ask of the main window.</summary>
internal interface IShell
{
    AppServices Services { get; }
    CommandRegistry Commands { get; }
    IWin32Window Window { get; }

    void ShowView(AppView view);
    void SetStatus(string text, bool busy = false);
    Task RunBuildAsync(Views.ProgressForm progress);

    /// <summary>Re-reads title, subtitle and header actions of the current view.</summary>
    void RefreshHeader();
}

/// <summary>
/// Base class for every screen shown in the main window. The page title, subtitle and the
/// buttons in the top-right corner come from the view; the shell renders them consistently.
/// </summary>
internal class AppView : UserControl
{
    public AppView()
    {
        BackColor = Theme.Canvas;
        Font = Theme.Body;
        Dock = DockStyle.Fill;
        DoubleBuffered = true;
    }

    public virtual string Title => string.Empty;
    public virtual string Subtitle => string.Empty;

    /// <summary>Key of the navigation item to highlight.</summary>
    public virtual string? NavKey => null;

    /// <summary>Buttons shown on the right of the page header.</summary>
    public virtual IEnumerable<Control> CreateHeaderActions() => [];

    /// <summary>Called every time the view becomes visible.</summary>
    public virtual void OnActivated() { }

    /// <summary>Called when another view replaces this one.</summary>
    public virtual void OnDeactivated() { }
}
