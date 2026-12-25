using System.ComponentModel;
using IntunePrepTool.App.Commands;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Views;

internal sealed record HubTile(AppCommandId Command, string Glyph, string Title, string Description);

/// <summary>Landing page of a navigation section: a grid of tiles, each running a command.</summary>
internal sealed class HubView : AppView
{
    private readonly IShell _shell;
    private readonly string _navKey;
    private readonly string _title;
    private readonly string _subtitle;
    private readonly List<(Tile Tile, AppCommandId Command)> _tiles = [];

    private HubView(IShell shell, string navKey, string title, string subtitle, IEnumerable<HubTile> tiles, string? note = null)
    {
        _shell = shell;
        _navKey = navKey;
        _title = title;
        _subtitle = subtitle;

        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.Transparent, Padding = new Padding(0, S(4), 0, 0) };
        flow.SizeChanged += (_, _) => flow.PerformLayout(); // the scroll bar otherwise keeps the range of the old size
        Controls.Add(flow);

        if (note is not null)
        {
            var bar = new InfoBar { Dock = DockStyle.Top };
            bar.Show(StatusKind.Info, string.Empty, note);
            Controls.Add(bar);
        }

        foreach (var t in tiles)
        {
            var tile = new Tile(t.Glyph, t.Title, t.Description);
            tile.Click += (_, _) => shell.Commands.Execute(t.Command);
            flow.Controls.Add(tile);
            _tiles.Add((tile, t.Command));
        }
    }

    public override string Title => _title;
    public override string Subtitle => _subtitle;
    public override string? NavKey => _navKey;

    public override void OnActivated()
    {
        foreach (var (tile, command) in _tiles)
        {
            var enabled = _shell.Commands.CanExecute(command);
            tile.Enabled = enabled;
            tile.Hint = enabled ? null : "Open or create a package first";
        }
    }

    public static HubView Build(IShell shell) => new(shell, "build", "Build & test", "Turn the package into scripts and .intunewin files, and test them on this device.",
    [
        new(AppCommandId.GenerateScripts, Icons.Code, "Generate scripts", "Create install, uninstall and detection scripts."),
        new(AppCommandId.OpenGeneratedSource, Icons.FolderOpen, "Open source", "Open the latest generated scripts and packaged files."),
        new(AppCommandId.TestInstall, Icons.Play, "Test install", "Test on this PC or in a clean Windows Sandbox, with live output."),
        new(AppCommandId.TestUninstall, Icons.Refresh, "Test uninstall", "Test the uninstall on this PC or in a clean Windows Sandbox."),
        new(AppCommandId.CaptureInSandbox, Icons.Computer, "Capture in Windows Sandbox", "The app installs by itself in a clean Windows. Set it up there and add your settings to the package."),
        new(AppCommandId.CreateIntunewin, Icons.Package, "Create .intunewin", "Package each Win32 app with the Win32 Content Prep Tool."),
        new(AppCommandId.OpenBuildOutput, Icons.FolderOpen, "Open output", "Open the latest successful .intunewin output."),
        new(AppCommandId.CreateDocumentation, Icons.Document, "Documentation", "Describe the package in a Word document, with your own template if you like."),
        new(AppCommandId.OpenPackageFolder, Icons.FolderOpen, "Open package folder", "Show the source and output folders in Explorer."),
    ], shell.Services.Session.HasProject ? null : "Open or create a package to use these steps.");

    public static HubView Upload(IShell shell) => new(shell, "upload", "Upload", "Publish Win32 apps to one or more Intune tenants.",
    [
        new(AppCommandId.UploadToIntune, Icons.Upload, "Upload current package", "Upload the System and/or User app, with logo, assignments and dependency."),
        new(AppCommandId.UploadExistingIntunewin, Icons.OpenFile, "Upload existing .intunewin", "Upload a .intunewin file that was created earlier."),
        new(AppCommandId.ChangeAssignments, Icons.People, "Change assignments", "See and change who gets an app that is already in Intune, without uploading it again."),
    ]);

    public static HubView Download(IShell shell) => new(shell, "download", "Download", "Get installers to package.",
    [
        new(AppCommandId.DownloadFromWinget, Icons.Download, "From Winget", "Search Winget and download the MSI, MSIX or EXE installer."),
        new(AppCommandId.DownloadFromMsStore, Icons.Shop, "From Microsoft Store", "Download an app with a Microsoft Store link."),
    ]);

    public static HubView Tools(IShell shell) => new(shell, "tools", "Tools", "Helpers for finding package IDs, install parameters and uninstall strings.",
    [
        new(AppCommandId.SearchWinget, Icons.Search, "Search Winget", "Find Winget IDs, details and available versions."),
        new(AppCommandId.SearchChocolatey, Icons.Library, "Search Chocolatey", "Find Chocolatey packages and their details."),
        new(AppCommandId.FindUninstallStrings, Icons.Document, "Find uninstall strings", "Search product codes and uninstall strings on this device."),
        new(AppCommandId.CaptureRegistry, Icons.Code, "Capture registry and files", "Compare registry values, files and folders together or separately. Review and add selected changes to a package."),
        new(AppCommandId.OpenMsiWithOrca, Icons.Package, "Open MSI with Orca", "Inspect MSI properties or create an MST transform."),
        new(AppCommandId.WingetRemediation, Icons.Refresh, "Winget remediation", "Create detection and remediation scripts that keep an app up to date."),
    ]);

    public static HubView Help(IShell shell) => new(shell, "help", "Help", "Guides and information.",
    [
        new(AppCommandId.HelpBasicSetup, Icons.Help, "How to: Basic setup", "Step-by-step setup guide on intunepreptool.com."),
        new(AppCommandId.HelpBuildingBlocks, Icons.Library, "How to: Building Blocks", "Registry, shortcuts and file/folder actions."),
        new(AppCommandId.HelpGitHub, Icons.Code, "GitHub repository", "Source code, issues and discussions."),
        new(AppCommandId.HelpReleaseNotes, Icons.Document, "Release notes", "What changed in each version."),
        new(AppCommandId.About, Icons.Info, "About IntunePrepTool", "Version and credits."),
    ]);

    /// <summary>Clickable card with an icon, title and description.</summary>
    private sealed class Tile : Card
    {
        private readonly string _glyph;
        private readonly string _title;
        private readonly string _description;
        private bool _hover;

        public Tile(string glyph, string title, string description)
        {
            _glyph = glyph;
            _title = title;
            _description = description;
            Size = new Size(S(340), S(112));
            Margin = new Padding(0, 0, S(16), S(16));
            Cursor = Cursors.Hand;
            TabStop = true;
            SetStyle(ControlStyles.Selectable, true);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string? Hint { get; set; }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; BorderColor = Enabled ? Theme.AccentSubtleBorder : Theme.Border; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; BorderColor = Theme.Border; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (e.KeyCode is Keys.Enter or Keys.Space && Enabled) OnClick(EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled) base.OnClick(e);
        }

        protected override AccessibleObject CreateAccessibilityInstance() =>
            new PressableAccessibleObject(this, () => OnClick(EventArgs.Empty), () => _title);

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var muted = !Enabled;

            Icons.DrawInCircle(g, _glyph, new Rectangle(S(20), S(22), S(40), S(40)), muted ? Theme.NeutralSubtle : Theme.AccentSubtle, muted ? Theme.TextTertiary : Theme.Accent, 12f);
            TextRenderer.DrawText(g, _title, Theme.BodyStrong, new Rectangle(S(76), S(22), Width - S(110), S(22)), muted ? Theme.TextTertiary : Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, Hint ?? _description, Theme.Caption, new Rectangle(S(76), S(46), Width - S(100), S(48)), Theme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (_hover && Enabled)
                Icons.Draw(g, Icons.ChevronRight, 9f, Theme.Accent, new Rectangle(Width - S(34), S(22), S(20), S(22)));

            if (Focused && ShowFocusCues)
                Painting.DrawRounded(g, Theme.Accent, new RectangleF(0, 0, Width, Height), Radius, S(2f));
        }
    }
}
