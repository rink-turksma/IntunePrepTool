using IntunePrepTool.App.Commands;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.App.Views.Editors;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

/// <summary>
/// The package in progress. Left: package details and the Win32 app(s) with their components.
/// Right: the editor of the selected item. Bottom: the build pipeline (1-5).
/// </summary>
internal sealed class PackageEditorView : AppView
{
    private readonly IShell _shell;
    private readonly ComponentList _list = new();
    private readonly Panel _editorHost = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(1) };
    private readonly Pill _validation = new() { Margin = new Padding(S(16), S(6), 0, 0) };
    private readonly ModernButton _add = new(string.Empty, ButtonVariant.Subtle, Icons.Add) { Margin = new Padding(S(2), 0, 0, 0) };
    private readonly ModernButton _remove = new(string.Empty, ButtonVariant.Subtle, Icons.Delete) { Margin = new Padding(S(2), 0, 0, 0) };
    private readonly ModernButton _copy = new(string.Empty, ButtonVariant.Subtle, Icons.Copy) { Margin = new Padding(S(2), 0, 0, 0) };
    private readonly ModernButton _moveUp = new(string.Empty, ButtonVariant.Subtle, Icons.Up) { Margin = new Padding(S(2), 0, 0, 0) };
    private readonly ModernButton _moveDown = new(string.Empty, ButtonVariant.Subtle, Icons.Down) { Margin = new Padding(S(2), 0, 0, 0) };
    private readonly ToolTip _toolTip = new();

    private EditorBase? _editor;
    private string _structure = string.Empty;
    private PackageProject? _boundProject;

    private readonly PackageController _packages;
    private readonly Control _buildBar;

    public PackageEditorView(IShell shell, PackageController packages)
    {
        _packages = packages;
        _shell = shell;

        _toolTip.SetToolTip(_add, "Add a component to the selected app, or a Win32 app");
        _toolTip.SetToolTip(_remove, "Remove (Del)");
        _add.AccessibleName = "Add";
        _add.Click += (_, _) => ShowAddMenu(_add);
        _toolTip.SetToolTip(_moveUp, "Move up");
        _toolTip.SetToolTip(_moveDown, "Move down");
        _toolTip.SetToolTip(_copy, "Copy component (Ctrl+D)");
        _copy.AccessibleName = "Copy component";
        _copy.Click += (_, _) => ShowCopyMenu(_copy);
        _remove.AccessibleName = "Remove";
        _moveUp.AccessibleName = "Move up";
        _moveDown.AccessibleName = "Move down";
        _remove.Click += (_, _) => RemoveSelected();
        _moveUp.Click += (_, _) => MoveSelected(-1);
        _moveDown.Click += (_, _) => MoveSelected(+1);

        // Left card: title + actions, list
        var leftCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(12), S(14), S(12), S(12)), Margin = new Padding(0, 0, S(16), 0) };
        var leftHeader = new TableLayoutPanel { Dock = DockStyle.Top, Height = S(40), ColumnCount = 2, BackColor = Color.Transparent };
        leftHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        leftHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        leftHeader.Controls.Add(Ui.Section("Structure").With(l => l.Margin = new Padding(S(8), S(6), 0, 0)), 0, 0);
        var actions = Ui.Row();
        actions.Controls.AddRange([_add, _copy, _moveUp, _moveDown, _remove]);
        leftHeader.Controls.Add(actions, 1, 0);
        leftCard.Controls.Add(_list);
        leftCard.Controls.Add(leftHeader);

        // Right card: editor
        var rightCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(2)), Margin = Padding.Empty };
        rightCard.Controls.Add(_editorHost);

        var body = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(380)));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Ui.FlexFirstColumn(body, S(310), S(380));
        body.Controls.Add(leftCard, 0, 0);
        body.Controls.Add(rightCard, 1, 0);

        Controls.Add(body);
        _buildBar = CreateBuildBar(id => _shell.Commands.Execute(id), _toolTip, _validation);
        Controls.Add(_buildBar);

        _list.SelectedIndexChanged += (_, _) => ShowEditorForSelection();
        _list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) RemoveSelected();
            if (e.KeyData == (Keys.Control | Keys.D)) ShowCopyMenu(_copy);
        };

        shell.Services.Session.ProjectChanged += OnProjectChanged;
        shell.Services.Session.ProjectReplaced += OnProjectReplaced;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        // The bar picks its height (one or two rows) from its width. That must be known before docking,
        // or the bar ends up behind the cards in a narrow window.
        if (_buildBar is not null) _buildBar.Width = ClientSize.Width;
        base.OnLayout(e);
    }

    private PackageProject? Project => _shell.Services.Session.Project;

    public override string Title => Project is null ? "Package editor" : $"{Project.FullName}{(Project.IsDirty ? " •" : string.Empty)}";

    public override string Subtitle => Project is null
        ? string.Empty
        : $"{Project.LayoutDescription}  ·  {Project.Components.Count} component(s)  ·  Customer: {Project.CustomerName ?? Core.Customers.Customer.AllName}";

    public override string? NavKey => "editor";

    public override IEnumerable<Control> CreateHeaderActions()
    {
        var save = new ModernButton("Save", ButtonVariant.Secondary, Icons.Save);
        save.Click += (_, _) => _shell.Commands.Execute(AppCommandId.SavePackage);
        var library = new ModernButton("Add to library", ButtonVariant.Secondary, Icons.Library);
        library.Click += (_, _) => _shell.Commands.Execute(AppCommandId.AddToLibrary);
        _toolTip.SetToolTip(library, "Copy the saved package with all its sources to the Package Library");
        var close = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Cancel);
        close.Click += (_, _) => _shell.Commands.Execute(AppCommandId.ClosePackage);
        _toolTip.SetToolTip(close, "Close package");
        close.AccessibleName = "Close package";
        return [library, save, close];
    }

    public override void OnActivated()
    {
        if (!ReferenceEquals(_boundProject, Project))
            _structure = string.Empty;
        RebuildList();
    }

    /// <summary>Selects a component in the list (used after "Add component").</summary>
    public void Select(PackageComponent component)
    {
        RebuildList();
        _list.Select(component);
    }

    private static Control CreateBuildBar(Action<AppCommandId> execute, ToolTip tips, Control validation)
    {
        var card = new Card { Padding = new Padding(S(14), S(10), S(8), S(8)) };
        var bar = Ui.Row();
        bar.WrapContents = true;
        bar.AutoSize = false;

        ModernButton Step(string text, AppCommandId id, string glyph, bool primary = false)
        {
            var b = new ModernButton(text, primary ? ButtonVariant.Primary : ButtonVariant.Secondary, glyph);
            b.Click += (_, _) => execute(id);
            return b;
        }

        void WithFolder(ModernButton step, string label, AppCommandId command, string hint)
        {
            var pair = Ui.Row();
            step.Margin = new Padding(0, 0, S(3), 0);
            var folder = Step(label, command, Icons.FolderOpen);
            folder.AccessibleName = hint;
            tips.SetToolTip(folder, hint);
            pair.Controls.AddRange([step, folder]);
            bar.Controls.Add(pair);
        }
        WithFolder(Step("1  Generate scripts", AppCommandId.GenerateScripts, Icons.Code, primary: true),
            "Source", AppCommandId.OpenGeneratedSource, "Open the latest generated scripts");
        bar.Controls.Add(Step("2  Test install", AppCommandId.TestInstall, Icons.Play));
        bar.Controls.Add(Step("3  Test uninstall", AppCommandId.TestUninstall, Icons.Refresh));
        var capture = Step("Capture settings", AppCommandId.CaptureInSandbox, Icons.Computer);
        tips.SetToolTip(capture, "Install this package in Windows Sandbox, set up the app there and add your settings to the package");
        bar.Controls.Add(capture);
        WithFolder(Step("4  Create .intunewin", AppCommandId.CreateIntunewin, Icons.Package),
            "Output", AppCommandId.OpenBuildOutput, "Open the latest .intunewin output");
        var document = Step("Documentation", AppCommandId.CreateDocumentation, Icons.Document);
        tips.SetToolTip(document, "Create a Word document that describes this package");
        bar.Controls.Add(document);
        bar.Controls.Add(Step("5  Upload", AppCommandId.UploadToIntune, Icons.Upload));
        bar.Controls.Add(validation);
        card.Controls.Add(bar);

        var wrapper = new Panel { Dock = DockStyle.Bottom, BackColor = Color.Transparent, Padding = new Padding(0, S(16), 0, 0) };
        wrapper.Controls.Add(card);
        foreach (Control item in bar.Controls)
            item.Margin = item.Margin with { Bottom = S(5) };
        // Everything is placed by hand: with docking, a bar that wraps to another row lags one layout pass behind.
        var sizing = false;
        void SizeBar()
        {
            var width = wrapper.Width - card.Padding.Horizontal;
            if (sizing || width <= 0) return;
            sizing = true;
            try
            {
                var height = bar.GetPreferredSize(new Size(width, 0)).Height;
                bar.Bounds = new Rectangle(card.Padding.Left, card.Padding.Top, width, height);
                wrapper.Height = wrapper.Padding.Vertical + card.Padding.Vertical + height;
                card.Bounds = new Rectangle(0, wrapper.Padding.Top, wrapper.Width, height + card.Padding.Vertical);
            }
            finally { sizing = false; }
        }
        wrapper.Layout += (_, _) => SizeBar();
        validation.SizeChanged += (_, _) => SizeBar();
        return wrapper;
    }

    private void OnProjectChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || Project is null) return;
        RebuildList();
        _editor?.RefreshStatus();
    }

    private void OnProjectReplaced(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        _structure = string.Empty;
        RebuildList();
    }

    /// <summary>Rebuilds the list only when components were added/removed/moved; otherwise repaints.</summary>
    private void RebuildList()
    {
        var project = Project;
        if (project is null)
        {
            _list.Items.Clear();
            ShowEditor(null);
            return;
        }

        var structure = project.ContextMode + "|" + project.ArchitectureMode + "|" + string.Join(",", project.Apps.Select(a => a.Key))
                        + "|" + string.Join(",", project.Components.Select(c => c.Id));
        if (structure != _structure || !ReferenceEquals(_boundProject, project))
        {
            _structure = structure;
            _boundProject = project;
            _list.Rebuild(project);
        }
        else
        {
            _list.Invalidate();
        }

        UpdateValidation(project);
        UpdateButtons();
    }

    private void UpdateValidation(PackageProject project)
    {
        var issues = project.Validate();
        var errors = issues.Count(i => i.Severity == ValidationSeverity.Error);
        var warnings = issues.Count(i => i.Severity == ValidationSeverity.Warning);
        if (errors > 0)
            _validation.Set($"{errors} item(s) to configure", Theme.Danger, Theme.DangerSubtle, Icons.Warning);
        else if (warnings > 0)
            _validation.Set($"{warnings} warning(s)", Theme.Warning, Theme.WarningSubtle, Icons.Warning);
        else
            _validation.Set("Package is complete", Theme.Success, Theme.SuccessSubtle, Icons.Check);
    }

    private void ShowEditorForSelection()
    {
        var project = Project;
        if (project is null || _list.SelectedItem is not ComponentList.Node node)
        {
            ShowEditor(null);
            UpdateButtons();
            return;
        }

        ShowEditor(node switch
        {
            ComponentList.ComponentNode c => ComponentEditorFactory.Create(c.Component, project),
            ComponentList.AppNode a => new Win32AppEditor(project, a.Target),
            ComponentList.DetailsNode => new PackageDetailsEditor(project, _shell.Services.Customers.GetAll().Select(c => c.Name)),
            _ => null
        });
        UpdateButtons();
    }

    public void RefreshExe(PackageComponent component)
    {
        if (Project?.Components.Contains(component) != true) return;
        if (_list.SelectedItem is ComponentList.ComponentNode node && node.Component == component)
            ShowEditorForSelection();
        else Select(component);
        if (_editor is ExeComponentEditor editor) editor.ShowUninstall();
    }

    private void ShowEditor(EditorBase? editor)
    {
        _editorHost.SuspendLayout();
        try { ReplaceEditor(editor); }
        finally { _editorHost.ResumeLayout(); } // also after an error, or every next editor would stay tiny
    }

    private void ReplaceEditor(EditorBase? editor)
    {
        _editor?.Dispose();
        _editorHost.Controls.Clear();
        _editor = editor;
        if (editor is MsiComponentEditor msiEditor)
            msiEditor.SavePackage += () => _shell.Commands.Execute(AppCommandId.SavePackage);
        if (editor is SourceEditorBase sourceEditor)
            sourceEditor.SavePackage += () => _shell.Commands.Execute(AppCommandId.SavePackage);
        if (editor is ExeComponentEditor exeEditor)
        {
            exeEditor.SavePackage += () => _shell.Commands.Execute(AppCommandId.SavePackage);
            exeEditor.TestAction += (exe, remove) => _packages.TestPackage(remove, exe);
            exeEditor.FindUninstall += _packages.FindUninstallStrings;
        }
        if (editor is not null)
            _editorHost.Controls.Add(editor);
    }

    private void UpdateButtons()
    {
        var project = Project;
        _add.Enabled = project is not null;
        _copy.Enabled = project is not null && _list.SelectedItem is ComponentList.ComponentNode;
        switch (_list.SelectedItem)
        {
            case ComponentList.ComponentNode { Component: var component } when project is not null:
            {
                var siblings = project.GetComponents(component.Target).ToList();
                var index = siblings.IndexOf(component);
                _moveUp.Enabled = index > 0;
                _moveDown.Enabled = index >= 0 && index < siblings.Count - 1;
                _remove.Enabled = true;
                break;
            }
            case ComponentList.AppNode { Target: var target } when project is not null:
            {
                var index = project.Targets.ToList().IndexOf(target);
                _moveUp.Enabled = index > 0;
                _moveDown.Enabled = index >= 0 && index < project.Targets.Count - 1;
                _remove.Enabled = project.Targets.Count > 1;
                break;
            }
            default:
                _moveUp.Enabled = _moveDown.Enabled = _remove.Enabled = false;
                break;
        }
        _toolTip.SetToolTip(_moveUp, _list.SelectedItem is ComponentList.AppNode ? "Install this app earlier" : "Move up");
        _toolTip.SetToolTip(_moveDown, _list.SelectedItem is ComponentList.AppNode ? "Install this app later" : "Move down");
    }

    /// <summary>
    /// "+" next to the arrows: on Package details it adds a Win32 app; on an app or one of its
    /// components it adds a component to that app, with "Add Win32 app" as a submenu.
    /// </summary>
    private void ShowAddMenu(Control anchor)
    {
        var project = Project;
        if (project is null) return;
        var menu = new ContextMenuStrip
        {
            Renderer = Theme.CreateMenuRenderer(), Font = Theme.Body, ShowImageMargin = true,
            ImageScalingSize = new Size(S(16), S(16)), Padding = new Padding(S(4))
        };
        var target = _list.SelectedItem switch
        {
            ComponentList.AppNode a => a.Target,
            ComponentList.ComponentNode c => c.Component.Target,
            _ => (AppTarget?)null
        };
        var appItems = ComponentMenuFactory.AddAppItems(project, AddApp).ToArray();
        if (target is { } app)
        {
            menu.Items.Add(new ToolStripLabel($"ADD TO {project.AppName(app).ToUpperInvariant()}")
                { Font = Theme.CaptionStrong, ForeColor = Theme.Accent, Padding = new Padding(0, S(4), 0, S(2)) });
            menu.Items.AddRange(ComponentMenuFactory.ForTarget(project, app, AddComponent).ToArray());
            menu.Items.Add(new ToolStripSeparator());
            var sub = new ToolStripMenuItem("Add Win32 app (.intunewin)")
            {
                Image = Icons.ToBitmap(Icons.Package, Theme.Accent)
            };
            sub.DropDownItems.AddRange(appItems);
            menu.Items.Add(sub);
        }
        else
        {
            menu.Items.Add(new ToolStripLabel("ADD WIN32 APP (.INTUNEWIN)")
                { Font = Theme.CaptionStrong, ForeColor = Theme.Accent, Padding = new Padding(0, S(4), 0, S(2)) });
            menu.Items.AddRange(appItems);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripLabel("Select an app to add components to it.") { ForeColor = Theme.TextTertiary, Font = Theme.Caption });
        }
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, anchor.Height + S(4)));
    }

    /// <summary>With one app the component is copied at once; otherwise a menu asks for the app.</summary>
    private void ShowCopyMenu(Control anchor)
    {
        if (Project is not { } project || _list.SelectedItem is not ComponentList.ComponentNode { Component: var component }) return;
        var targets = project.Targets.Where(t => project.CanAdd(component.Kind, t)).ToList();
        if (targets is [var only])
        {
            Copy(component, only);
            return;
        }
        var menu = new ContextMenuStrip
        {
            Renderer = Theme.CreateMenuRenderer(), Font = Theme.Body, ShowImageMargin = true,
            ImageScalingSize = new Size(S(16), S(16)), Padding = new Padding(S(4))
        };
        menu.Items.Add(new ToolStripLabel("COPY TO") { Font = Theme.CaptionStrong, ForeColor = Theme.Accent, Padding = new Padding(0, S(4), 0, S(2)) });
        foreach (var target in targets)
        {
            var item = new ToolStripMenuItem($"{project.AppName(target)}   ·   {(target == component.Target ? "same app" : target.DisplayName(true))}")
            {
                Image = Icons.ToBitmap(Icons.For(target.Context), Theme.ContextColor(target.Context)), Padding = new Padding(0, S(3), 0, S(3))
            };
            item.Click += (_, _) => Copy(component, target);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(anchor, new Point(0, anchor.Height + S(4)));
    }

    private async void Copy(PackageComponent component, AppTarget target)
    {
        if (await _packages.CopyComponentAsync(component, target) is { } copy && !IsDisposed)
            Select(copy);
    }

    private void AddComponent(ComponentKind kind, AppTarget target)
    {
        var component = Project?.AddComponent(kind, target);
        if (component is not null)
            Select(component);
    }

    private void AddApp(AppTarget target)
    {
        if (Project is null) return;
        var added = Project.AddApp(target);
        RebuildList();
        _list.SelectApp(added.Target);
    }

    private void RemoveSelected()
    {
        var project = Project;
        if (project is null) return;
        if (_list.SelectedItem is ComponentList.AppNode { Target: var target })
        {
            if (project.Targets.Count <= 1) return;
            var count = project.GetComponents(target).Count();
            var appPage = new TaskDialogPage
            {
                Caption = "Remove Win32 app",
                Heading = $"Remove {project.AppName(target)}?",
                Text = count == 0 ? "The app has no components." : $"Its {count} component(s) are removed as well.",
                Icon = TaskDialogIcon.Warning,
                Buttons = { TaskDialogButton.Yes, TaskDialogButton.No },
                DefaultButton = TaskDialogButton.No
            };
            if (TaskDialog.ShowDialog(_shell.Window, appPage) == TaskDialogButton.Yes)
                project.RemoveApp(target);
            return;
        }

        if (_list.SelectedItem is not ComponentList.ComponentNode { Component: var component })
            return;

        var page = new TaskDialogPage
        {
            Caption = "Remove component",
            Heading = $"Remove {component.Title}?",
            Text = $"It will be removed from {project.AppName(component.Target)} ({component.Target.DisplayName(project.ShowArchitecture)}).",
            Icon = TaskDialogIcon.Warning,
            Buttons = { TaskDialogButton.Yes, TaskDialogButton.No }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) == TaskDialogButton.Yes)
            project.RemoveComponent(component);
    }

    private void MoveSelected(int direction)
    {
        var project = Project;
        if (project is null) return;
        if (_list.SelectedItem is ComponentList.AppNode { Target: var target })
        {
            if (project.MoveApp(target, direction))
            {
                RebuildList();
                _list.SelectApp(target);
            }
            return;
        }
        if (_list.SelectedItem is ComponentList.ComponentNode { Component: var component } && project.MoveComponent(component, direction))
            Select(component);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shell.Services.Session.ProjectChanged -= OnProjectChanged;
            _shell.Services.Session.ProjectReplaced -= OnProjectReplaced;
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Owner-drawn list: package details, the Win32 app(s) and their components with status.</summary>
internal sealed class ComponentList : ListBox
{
    internal abstract record Node;
    internal sealed record DetailsNode(PackageProject Project) : Node;
    internal sealed record AppNode(PackageProject Project, AppTarget Target) : Node;
    internal sealed record ComponentNode(PackageComponent Component) : Node;

    private int _hover = -1;

    public ComponentList()
    {
        Dock = DockStyle.Fill;
        BorderStyle = BorderStyle.None;
        DrawMode = DrawMode.OwnerDrawVariable;
        IntegralHeight = false;
        BackColor = Theme.Surface;
        Font = Theme.Body;
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
    }

    public void Rebuild(PackageProject project)
    {
        var selected = SelectedItem;
        BeginUpdate();
        Items.Clear();
        Items.Add(new DetailsNode(project));
        foreach (var app in project.GetWin32Apps())
        {
            Items.Add(new AppNode(project, app.Target));
            foreach (var component in app.Components)
                Items.Add(new ComponentNode(component));
        }
        EndUpdate();

        var index = selected switch
        {
            ComponentNode c => IndexOf(n => n is ComponentNode cn && cn.Component.Id == c.Component.Id),
            AppNode a => IndexOf(n => n is AppNode an && an.Target == a.Target),
            _ => 0
        };
        SelectedIndex = index >= 0 ? index : 0;
    }

    public void Select(PackageComponent component)
    {
        var index = IndexOf(n => n is ComponentNode c && c.Component.Id == component.Id);
        if (index >= 0) SelectedIndex = index;
    }

    public void SelectApp(AppTarget target)
    {
        var index = IndexOf(n => n is AppNode a && a.Target == target);
        if (index >= 0) SelectedIndex = index;
    }

    private int IndexOf(Func<Node, bool> predicate)
    {
        for (var i = 0; i < Items.Count; i++)
            if (Items[i] is Node n && predicate(n)) return i;
        return -1;
    }

    protected override void OnMeasureItem(MeasureItemEventArgs e)
    {
        e.ItemHeight = Items[e.Index] switch
        {
            AppNode => S(62),
            DetailsNode => S(54),
            _ => S(44)
        };
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var index = IndexFromPoint(e.Location);
        if (index != _hover)
        {
            var old = _hover;
            _hover = index;
            if (old >= 0 && old < Items.Count) Invalidate(GetItemRectangle(old));
            if (index >= 0) Invalidate(GetItemRectangle(index));
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover >= 0 && _hover < Items.Count) Invalidate(GetItemRectangle(_hover));
        _hover = -1;
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        var g = e.Graphics;
        var b = e.Bounds;
        var selected = (e.State & DrawItemState.Selected) != 0;

        using (var back = new SolidBrush(Theme.Surface)) g.FillRectangle(back, b);

        switch (Items[e.Index])
        {
            case DetailsNode d:
                DrawSelection(g, b, selected, e.Index);
                Icons.DrawInCircle(g, Icons.Package, new Rectangle(b.X + S(10), b.Y + S(10), S(34), S(34)), Theme.AccentSubtle, Theme.Accent, 11f);
                TextRenderer.DrawText(g, "Package details", Theme.BodyStrong, new Rectangle(b.X + S(54), b.Y + S(10), b.Width - S(64), S(20)), Theme.Text, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, d.Project.FullName, Theme.Caption, new Rectangle(b.X + S(54), b.Y + S(30), b.Width - S(64), S(18)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                break;

            case AppNode a:
            {
                var app = a.Project.GetWin32Apps().First(x => x.Target == a.Target);
                var context = a.Target.Context;
                var top = new Rectangle(b.X, b.Y + S(10), b.Width, b.Height - S(10));
                using (var pen = new Pen(Theme.Border)) g.DrawLine(pen, b.X + S(8), b.Y + S(4), b.Right - S(8), b.Y + S(4));
                DrawSelection(g, top, selected, e.Index);
                Icons.DrawInCircle(g, Icons.For(context), new Rectangle(top.X + S(10), top.Y + S(8), S(34), S(34)), Theme.ContextSubtle(context), Theme.ContextColor(context), 11f);
                TextRenderer.DrawText(g, a.Target.DisplayName(a.Project.ShowArchitecture), Theme.BodyStrong, new Rectangle(top.X + S(54), top.Y + S(7), top.Width - S(64), S(20)), Theme.ContextColor(context), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                var caption = app.DependsOn.Count > 0
                    ? $"{app.DisplayName}  ·  after {string.Join(", ", app.DependsOn.Select(d => d.DisplayName(a.Project.ShowArchitecture).Replace(" app", string.Empty)))}"
                    : app.DisplayName;
                TextRenderer.DrawText(g, caption, Theme.Caption, new Rectangle(top.X + S(54), top.Y + S(27), top.Width - S(64), S(18)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                break;
            }

            case ComponentNode c:
            {
                var r = new Rectangle(b.X + S(22), b.Y, b.Width - S(22), b.Height);
                DrawSelection(g, r, selected, e.Index);
                var color = Theme.ContextColor(c.Component.Context);
                Icons.Draw(g, Icons.For(c.Component.Kind), 11f, color, new Rectangle(r.X + S(8), r.Y, S(28), r.Height));
                TextRenderer.DrawText(g, c.Component.Title, Theme.Body, new Rectangle(r.X + S(42), r.Y, r.Width - S(80), r.Height), Theme.Text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                var issues = c.Component.Validate().ToList();
                var kind = issues.Any(i => i.Severity == ValidationSeverity.Error) ? StatusKind.Danger : issues.Count > 0 ? StatusKind.Warning : StatusKind.Success;
                var (_, fore, _) = StatusIcon.Style(kind);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var dot = new SolidBrush(fore);
                g.FillEllipse(dot, r.Right - S(22), r.Y + r.Height / 2 - S(4), S(8), S(8));
                break;
            }
        }
    }

    private void DrawSelection(Graphics g, Rectangle r, bool selected, int index)
    {
        var rect = new RectangleF(r.X + S(2), r.Y + S(2), r.Width - S(6), r.Height - S(4));
        if (selected)
        {
            Painting.FillRounded(g, Theme.AccentSubtle, rect, S(6));
            Painting.FillRounded(g, Theme.Accent, new RectangleF(rect.X, rect.Y + S(10), S(3), rect.Height - S(20)), S(1.5f));
        }
        else if (index == _hover)
        {
            Painting.FillRounded(g, Theme.SurfaceSubtle, rect, S(6));
        }
    }
}
