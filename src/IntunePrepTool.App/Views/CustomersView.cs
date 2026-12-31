using System.ComponentModel;
using System.Diagnostics;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Customers and the fixed default for all organizations: a list on the left, the editor on the right. You choose one folder per customer;
/// Packages, Downloads and BuildingBlocks are created below it automatically.
/// </summary>
internal sealed class CustomersView : AppView
{
    private static readonly int InputWidth = S(460);

    private readonly IShell _shell;
    private readonly ICustomerRepository _repository;
    private readonly CustomerList _list = new();
    private readonly ScrollStack _editor = new();
    private readonly InfoBar _message = new() { Visible = false };
    private readonly Label _editorTitle = Ui.Section("New customer");
    private readonly TextBox _name;
    private Control _nameField = null!;
    private readonly Label _about = Ui.Secondary("The default. For packages that go to more than one tenant or customer: devices do not get the name of a customer, and the " +
        "Package Library shares them with everyone. New customers start with these log folders. The folder is optional: without one, packages start in Documents.", S(620));
    private readonly TextBox _root;
    private readonly TextBox _systemLog;
    private readonly TextBox _userLog;
    private readonly ModernComboBox _tenant = new(editable: true);
    private readonly InputFrame _nameFrame;
    private readonly InputFrame _rootFrame;
    private readonly InputFrame _systemLogFrame;
    private readonly InputFrame _userLogFrame;
    private readonly List<FolderRow> _folderRows = [];
    private readonly ModernButton _save = new("Save customer", ButtonVariant.Primary, Icons.Save);
    private readonly ModernButton _activate = new("Use this customer", ButtonVariant.Secondary, Icons.Check);
    private readonly ModernButton _delete = new("Delete", ButtonVariant.Subtle, Icons.Delete);
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 350 };

    private Customer? _original;
    private bool IsDefault => Customer.IsAll(_original?.Name);
    private bool _loading;
    private bool _dirty;
    private int _statusVersion;
    private bool _focusNameOnLoad;

    public CustomersView(IShell shell)
    {
        _shell = shell;
        _repository = shell.Services.Customers;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent, Margin = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(300)));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Left: customer list
        var listCard = new Card { Dock = DockStyle.Fill, Padding = new Padding(S(6), S(8), S(6), S(8)), Margin = new Padding(0, 0, S(16), S(12)) };
        listCard.Controls.Add(_list);
        _list.SelectedIndexChanged += (_, _) => OnListSelectionChanged();
        layout.Controls.Add(listCard, 0, 0);

        // Right: editor
        _nameFrame = InputFrame.ForText(out _name, placeholder: "e.g. Contoso");
        _rootFrame = InputFrame.ForText(out _root, placeholder: @"e.g. D:\Customers\Contoso or \\server\share\Contoso");
        _systemLogFrame = InputFrame.ForText(out _systemLog, placeholder: Customer.DefaultSystemLogFolder);
        _userLogFrame = InputFrame.ForText(out _userLog, placeholder: Customer.DefaultUserLogFolder);
        BuildEditor();
        layout.Controls.Add(_editor, 1, 0);
        Ui.FlexFirstColumn(layout, S(220), S(300));
        Controls.Add(layout);

        _name.TextChanged += (_, _) => MarkDirty();
        _root.TextChanged += (_, _) => { MarkDirty(); UpdateFolderPreview(); };
        _systemLog.TextChanged += (_, _) => MarkDirty();
        _userLog.TextChanged += (_, _) => MarkDirty();
        _tenant.TextChanged += (_, _) => MarkDirty();
        _statusTimer.Tick += async (_, _) => { _statusTimer.Stop(); await RefreshFolderStatusAsync(); };

        _save.Click += (_, _) => Save();
        _activate.Click += (_, _) => Activate();
        _delete.Click += (_, _) => Delete();

        LoadTenants();
        Reload(select: _shell.Services.Session.CustomerName);
    }

    public override string Title => "Organizations / Customers";
    public override string Subtitle => "One folder per customer, and a default for packages that are for all organizations.";
    public override string? NavKey => "customers";

    public override IEnumerable<Control> CreateHeaderActions()
    {
        if (LegacyCustomerImport.Available())
        {
            var import = new ModernButton("Import from 1.x", ButtonVariant.Secondary, Icons.Download);
            import.Click += (_, _) => ImportLegacy();
            yield return import;
        }

        var add = new ModernButton("New customer", ButtonVariant.Primary, Icons.Add);
        add.Click += (_, _) => { if (ConfirmLeave()) StartNew(); };
        yield return add;
    }

    public override void OnDeactivated()
    {
        if (!_dirty) return;
        var save = new TaskDialogButton("Save");
        var page = new TaskDialogPage
        {
            Caption = "Customers",
            Heading = $"Save changes to {(_original?.Name ?? "the new customer")}?",
            Icon = TaskDialogIcon.Warning,
            Buttons = { save, new TaskDialogButton("Don't save") }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) == save && !Save(quiet: true))
            MessageBox.Show(_shell.Window, string.Join(Environment.NewLine, CurrentInput().Validate(_repository.GetAll(), _original?.Name)),
                "The customer was not saved", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        _dirty = false;
    }

    // ---- Building the editor -------------------------------------------------------------

    private void BuildEditor()
    {
        _editor.Add(_message);

        var general = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(10)) };
        general.Add(_editorTitle).Margin = new Padding(0, 0, 0, S(14));
        general.Add(_about).Margin = new Padding(0, 0, 0, S(14));
        general.Add(_nameField = Ui.Field("Name", _nameFrame, null, InputWidth), stretch: false);

        var rootRow = Ui.Row();
        _rootFrame.Width = InputWidth;
        rootRow.Controls.Add(_rootFrame);
        rootRow.Controls.Add(new ModernButton("Browse...", ButtonVariant.Secondary, Icons.FolderOpen).With(b =>
        {
            b.Margin = new Padding(S(8), 0, 0, 0);
            b.Click += (_, _) => BrowseRoot();
        }));
        general.Add(Ui.Field("Folder", rootRow,
            "Local folder or network share. The subfolders below are created in it when you save.", InputWidth), stretch: false);

        general.Add(Ui.Field("Default tenant", _tenant, "Used for uploads to Intune. Tenants are managed under Tenants.", InputWidth), stretch: false);
        _editor.Add(general);

        var folders = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(12)) };
        folders.Add(Ui.Section("Folders")).Margin = new Padding(0, 0, 0, S(2));
        folders.Add(Ui.Secondary("Created automatically. You cannot change these names, so every customer has the same layout.")).Margin = new Padding(0, 0, 0, S(10));
        foreach (var kind in Enum.GetValues<CustomerFolderKind>())
        {
            var row = new FolderRow(kind);
            _folderRows.Add(row);
            folders.Add(row);
        }
        _editor.Add(folders);

        var devices = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(10)) };
        devices.Add(Ui.Section("Log folders on devices")).Margin = new Padding(0, 0, 0, S(2));
        devices.Add(Ui.Secondary("Where the generated install and uninstall scripts write their logs. Environment variables such as %LOCALAPPDATA% are expanded on the device.")).Margin = new Padding(0, 0, 0, S(12));
        devices.Add(Ui.Field("System app", _systemLogFrame,
            "Scripts run as SYSTEM. ProgramData keeps the logs in one place for every user.", InputWidth), stretch: false);
        devices.Add(Ui.Field("User app", _userLogFrame,
            "Scripts run as the signed-in user without admin rights, so the logs go to the user's own profile.", InputWidth), stretch: false);
        devices.Add(new ModernButton("Use the recommended folders", ButtonVariant.Subtle, Icons.Refresh).With(b =>
        {
            b.Margin = new Padding(-S(8), 0, 0, S(10));
            b.Click += (_, _) =>
            {
                _systemLog.Text = Customer.DefaultSystemLogFolder;
                _userLog.Text = Customer.DefaultUserLogFolder;
            };
        }), stretch: false);
        _editor.Add(devices);

        var actions = Ui.Row(S(16));
        actions.Controls.Add(_save);
        actions.Controls.Add(_activate.With(b => b.Margin = new Padding(S(8), 0, 0, 0)));
        actions.Controls.Add(_delete.With(b => b.Margin = new Padding(S(8), 0, 0, 0)));
        _editor.Add(actions);
    }

    private void LoadTenants()
    {
        var tenants = JsonFileStore.Load<List<Tenant>>(AppPaths.TenantsFile);
        _tenant.Items.Clear();
        foreach (var tenant in tenants.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase))
            _tenant.Items.Add(tenant.Name);
    }

    // ---- List and selection -------------------------------------------------------------

    private void Reload(string? select)
    {
        Customer[] customers = [_repository.Default, .. _repository.GetAll()];
        _list.SetCustomers(customers, _shell.Services.Session.CustomerName ?? Customer.AllName);

        var index = select is null ? -1 : customers.ToList().FindIndex(c => string.Equals(c.Name, select, StringComparison.OrdinalIgnoreCase));
        if (index < 0 && select is null) index = 0; // the default

        if (index >= 0)
        {
            _list.SelectedIndex = index;
            ShowCustomer(customers[index]);
        }
        else
        {
            StartNew();
        }
    }

    private void OnListSelectionChanged()
    {
        if (_loading || _list.SelectedItem is not Customer customer) return;
        if (_original is not null && string.Equals(_original.Name, customer.Name, StringComparison.OrdinalIgnoreCase)) return;

        if (!ConfirmLeave())
        {
            _loading = true;
            _list.SelectedIndex = _original is null ? -1 : _list.IndexOfName(_original.Name);
            _loading = false;
            return;
        }
        ShowCustomer(customer);
    }

    private void ShowCustomer(Customer customer)
    {
        _loading = true;
        _original = customer;
        _editorTitle.Text = customer.Name;
        _name.Text = customer.Name;
        _root.Text = customer.RootFolder;
        _systemLog.Text = customer.SystemLogFolder;
        _userLog.Text = customer.UserLogFolder;
        _tenant.Text = customer.DefaultTenantName ?? string.Empty;
        _loading = false;

        _dirty = false;
        _message.Visible = false;
        UpdateButtons();
        UpdateFolderPreview();
    }

    private void StartNew()
    {
        _loading = true;
        _original = null;
        _list.SelectedIndex = -1;
        _editorTitle.Text = "New customer";
        _name.Text = string.Empty;
        _root.Text = string.Empty;
        var standard = _repository.Default;
        _systemLog.Text = standard.SystemLogFolder;
        _userLog.Text = standard.UserLogFolder;
        _tenant.Text = string.Empty;
        _loading = false;

        _dirty = false;
        _message.Visible = false;
        UpdateButtons();
        UpdateFolderPreview();
        if (IsHandleCreated) BeginInvoke(() => _name.Focus());
        else _focusNameOnLoad = true;
    }

    // ---- Editing -------------------------------------------------------------------------

    private void MarkDirty()
    {
        if (_loading) return;
        _dirty = true;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var existing = _original is not null;
        _delete.Visible = existing && !IsDefault;
        _nameField.Visible = !IsDefault;
        _about.Visible = IsDefault;
        _activate.Text = IsDefault ? "Use for new packages" : "Use this customer";
        _activate.Visible = existing && !string.Equals(_shell.Services.Session.CustomerName ?? Customer.AllName, _original!.Name, StringComparison.OrdinalIgnoreCase);
        _save.Text = existing ? "Save changes" : "Create customer";
    }

    private Customer CurrentInput() => new()
    {
        Name = _name.Text.Trim(),
        RootFolder = _root.Text.Trim(),
        SystemLogFolder = _systemLog.Text.Trim(),
        UserLogFolder = _userLog.Text.Trim(),
        DefaultTenantName = string.IsNullOrWhiteSpace(_tenant.Text) ? null : _tenant.Text.Trim()
    };

    private void UpdateFolderPreview()
    {
        var customer = CurrentInput();
        var folders = customer.Folders;
        for (var i = 0; i < _folderRows.Count; i++)
        {
            _folderRows[i].SetPath(folders[i].Path, folders[i].DisplayName, folders[i].Description);
            if (folders[i].Path.Length == 0) _folderRows[i].SetState(FolderState.NoRoot);
        }

        _statusTimer.Stop();
        _statusTimer.Start();
    }

    /// <summary>Directory.Exists can block on network shares, so it runs in the background.</summary>
    private async Task RefreshFolderStatusAsync()
    {
        var version = ++_statusVersion;
        var paths = _folderRows.Select(r => r.Path).ToList();
        var root = _root.Text.Trim();

        var result = await Task.Run(() =>
        {
            var reachable = root.Length > 0 && Customer.IsAbsoluteWindowsPath(root) && RootReachable(root);
            return (reachable, exists: paths.Select(p => p.Length > 0 && reachable && Directory.Exists(p)).ToList());
        });

        if (version != _statusVersion || IsDisposed) return;
        for (var i = 0; i < _folderRows.Count; i++)
        {
            var state = paths[i].Length == 0 ? FolderState.NoRoot
                : result.exists[i] ? FolderState.Exists
                : result.reachable ? FolderState.WillBeCreated
                : FolderState.Unreachable;
            _folderRows[i].SetState(state);
        }
    }

    /// <summary>True when the drive or share (or an existing parent) is there, so the folders can be created.</summary>
    private static bool RootReachable(string root)
    {
        try
        {
            var current = new DirectoryInfo(root);
            while (current is not null)
            {
                if (current.Exists) return true;
                current = current.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
        }
        return false;
    }

    private void BrowseRoot()
    {
        var current = _root.Text.Trim();
        var others = _repository.GetAll().Where(c => !string.Equals(c.Name, _original?.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var initial = Directory.Exists(current) ? current
            : others.Select(c => Path.GetDirectoryName(c.RootFolder.TrimEnd('\\'))).FirstOrDefault(Directory.Exists) ?? string.Empty;

        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the folder for this customer",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = initial
        };
        if (dialog.ShowDialog(_shell.Window) != DialogResult.OK) return;

        var picked = dialog.SelectedPath;
        var name = _name.Text.Trim();

        // Picked the folder that holds the other customers? Offer a subfolder named after this customer.
        var holdsOthers = others.Any(c => string.Equals(Path.GetDirectoryName(c.RootFolder.TrimEnd('\\')), picked.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (holdsOthers && name.Length > 0)
        {
            var sub = Path.Combine(picked, name);
            var useSub = new TaskDialogButton($"Use {sub}");
            var page = new TaskDialogPage
            {
                Caption = "Customer folder",
                Heading = "Create a subfolder for this customer?",
                Text = $"{picked} contains the folders of other customers.",
                Icon = TaskDialogIcon.Information,
                Buttons = { useSub, new TaskDialogButton($"Use {picked}") }
            };
            if (TaskDialog.ShowDialog(_shell.Window, page) == useSub)
                picked = sub;
        }

        _root.Text = picked;
    }

    // ---- Commands ------------------------------------------------------------------------

    /// <summary>Validates and saves. Returns false when nothing was saved.</summary>
    private bool Save(bool quiet = false)
    {
        var customer = CurrentInput();
        var errors = customer.Validate(_repository.GetAll(), _original?.Name);
        if (errors.Count > 0)
        {
            if (!quiet) _message.Show(StatusKind.Danger, "Check the customer", string.Join(Environment.NewLine, errors));
            return false;
        }

        try
        {
            _repository.Save(customer, _original?.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!quiet) _message.Show(StatusKind.Danger, "The customer could not be saved", ex.Message);
            return false;
        }

        var session = _shell.Services.Session;
        var first = _original is null && _repository.GetAll().Count == 1;
        var renamed = _original is not null && !string.Equals(_original.Name, customer.Name, StringComparison.Ordinal);
        if (session.CustomerName is null && first || (renamed && string.Equals(session.CustomerName, _original!.Name, StringComparison.OrdinalIgnoreCase)))
            session.CustomerName = customer.Name;
        _shell.Services.Settings.LastCustomer = session.CustomerName;
        _shell.Services.Settings.Save();

        string? folderError = null;
        try { customer.EnsureFolders(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            folderError = ex.Message;
        }

        _dirty = false;
        if (quiet) return true;

        Reload(select: customer.Name);
        var warnings = customer.Warnings();
        if (folderError is null && warnings.Count > 0)
            _message.Show(StatusKind.Warning, $"{customer.Name} saved", string.Join(Environment.NewLine, warnings));
        else if (folderError is null)
            _message.Show(StatusKind.Success, $"{customer.Name} saved", customer.RootFolder.Length == 0 ? "New packages start in Documents." : $"The folders are ready in {customer.RootFolder}.");
        else
            _message.Show(StatusKind.Warning, $"{customer.Name} saved, but the folders could not be created", folderError);
        _message.Visible = true;
        return true;
    }

    private void Activate()
    {
        if (_original is null) return;
        if (_dirty && !Save()) return;
        _shell.Services.Session.CustomerName = Customer.Named(_original.Name);
        _shell.Services.Settings.LastCustomer = _shell.Services.Session.CustomerName;
        _shell.Services.Settings.Save();
        _list.SetActive(_original.Name);
        UpdateButtons();
        _message.Show(StatusKind.Success, IsDefault ? "New packages are for all organizations now" : $"{_original.Name} is now the active customer", _original.RootFolder.Length == 0 ? "New packages start in Documents." : "New packages are stored in its package folder.");
    }

    private void Delete()
    {
        if (_original is null || IsDefault) return;
        var delete = new TaskDialogButton("Delete");
        var page = new TaskDialogPage
        {
            Caption = "Delete customer",
            Heading = $"Delete {_original.Name}?",
            Text = $"The customer is removed from IntunePrepTool. Files in {_original.RootFolder} are not deleted.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { delete, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != delete) return;

        try
        {
            _repository.Delete(_original.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "The customer could not be deleted", ex.Message);
            return;
        }

        if (string.Equals(_shell.Services.Session.CustomerName, _original.Name, StringComparison.OrdinalIgnoreCase))
        {
            _shell.Services.Session.CustomerName = null;
            _shell.Services.Settings.LastCustomer = null;
            _shell.Services.Settings.Save();
        }

        var name = _original.Name;
        _dirty = false;
        Reload(select: null);
        _message.Show(StatusKind.Info, $"{name} deleted", "The files on disk were kept.");
    }

    private void ImportLegacy()
    {
        if (!ConfirmLeave()) return;

        IReadOnlyList<LegacyCustomer> legacy;
        try
        {
            legacy = LegacyCustomerImport.Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "The 1.x customers could not be read", ex.Message);
            return;
        }

        var existing = _repository.GetAll();
        var toImport = legacy.Where(l => existing.All(c => !string.Equals(c.Name, l.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (toImport.Count == 0)
        {
            _message.Show(StatusKind.Info, "Nothing to import", "All customers from IntunePrepTool 1.x are already in the list.");
            return;
        }

        var import = new TaskDialogButton($"Import {toImport.Count}");
        var page = new TaskDialogPage
        {
            Caption = "Import from IntunePrepTool 1.x",
            Heading = $"Import {toImport.Count} customer(s)?",
            Text = string.Join(Environment.NewLine, toImport.Select(c => $"• {c.Name}")) + Environment.NewLine + Environment.NewLine +
                   "The 1.x package folder becomes the customer folder. The subfolders are created when you save a customer; existing files are not moved.",
            Icon = TaskDialogIcon.Information,
            Buttons = { import, TaskDialogButton.Cancel }
        };
        if (TaskDialog.ShowDialog(_shell.Window, page) != import) return;

        foreach (var customer in toImport.Select(l => l.ToCustomer()).Where(c => c.Validate(existing, null).Count == 0))
            _repository.Save(customer);

        _dirty = false;
        Reload(select: toImport[0].Name);
        _message.Show(StatusKind.Success, $"{toImport.Count} customer(s) imported", "Check the customer folder of each customer and save it to create the subfolders.");
    }

    /// <summary>Asks what to do with unsaved changes. False = stay.</summary>
    private bool ConfirmLeave()
    {
        if (!_dirty) return true;
        var save = new TaskDialogButton("Save");
        var discard = new TaskDialogButton("Don't save");
        var page = new TaskDialogPage
        {
            Caption = "Customers",
            Heading = $"Save changes to {(_original?.Name ?? "the new customer")}?",
            Icon = TaskDialogIcon.Warning,
            Buttons = { save, discard, TaskDialogButton.Cancel }
        };
        var answer = TaskDialog.ShowDialog(_shell.Window, page);
        if (answer == save) return Save();
        if (answer == discard) { _dirty = false; return true; }
        return false;
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (_focusNameOnLoad)
        {
            _focusNameOnLoad = false;
            BeginInvoke(() => _name.Focus());
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _statusTimer.Dispose();
        base.Dispose(disposing);
    }

    // ---- Controls ------------------------------------------------------------------------

    private enum FolderState { NoRoot, Exists, WillBeCreated, Unreachable }

    /// <summary>One automatic subfolder: icon, name, full path, status and an Open button.</summary>
    private sealed class FolderRow : Control
    {
        private readonly CustomerFolderKind _kind;
        private readonly ModernButton _open = new("Open", ButtonVariant.Subtle, Icons.FolderOpen);
        private string _title = string.Empty;
        private string _description = string.Empty;
        private FolderState _state = FolderState.NoRoot;

        public FolderRow(CustomerFolderKind kind)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            _kind = kind;
            Height = S(64);
            Margin = Padding.Empty;
            BackColor = Theme.Surface;
            _open.Visible = false;
            _open.Click += (_, _) => OpenFolder();
            Controls.Add(_open);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string Path { get; private set; } = string.Empty;

        public void SetPath(string path, string title, string description)
        {
            Path = path;
            _title = title;
            _description = description;
            AccessibleName = $"{title}: {(path.Length == 0 ? "no folder chosen" : path)}";
            Invalidate();
        }

        public void SetState(FolderState state)
        {
            _state = state;
            _open.Visible = state == FolderState.Exists;
            Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            if (_open is null) return;
            var size = _open.GetPreferredSize(Size.Empty);
            _open.Bounds = new Rectangle(Width - size.Width, (Height - size.Height) / 2, size.Width, size.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            using (var line = new Pen(Theme.Border))
                g.DrawLine(line, 0, 0, Width, 0);

            var glyph = _kind switch
            {
                CustomerFolderKind.Packages => Icons.Package,
                CustomerFolderKind.Downloads => Icons.Download,
                _ => Icons.Library
            };
            Icons.DrawInCircle(g, glyph, new Rectangle(0, (Height - S(34)) / 2, S(34), S(34)), Theme.AccentSubtle, Theme.Accent, 11f);

            var (label, fore, back) = _state switch
            {
                FolderState.Exists => ("Ready", Theme.Success, Theme.SuccessSubtle),
                FolderState.WillBeCreated => ("Created on save", Theme.Accent, Theme.AccentSubtle),
                FolderState.Unreachable => ("Not reachable", Theme.Warning, Theme.WarningSubtle),
                _ => (string.Empty, Theme.TextSecondary, Theme.NeutralSubtle)
            };

            var right = Width - (_open.Visible ? _open.Width + S(12) : 0);
            var pillWidth = 0;
            if (label.Length > 0)
            {
                pillWidth = TextRenderer.MeasureText(label, Theme.CaptionStrong, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width + S(20);
                var pill = new RectangleF(right - pillWidth, (Height - S(22)) / 2f, pillWidth, S(22));
                Painting.FillRounded(g, back, pill, S(11));
                TextRenderer.DrawText(g, label, Theme.CaptionStrong, Rectangle.Round(pill), fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }

            var textX = S(48);
            var textWidth = Math.Max(S(60), right - pillWidth - S(16) - textX);
            TextRenderer.DrawText(g, _title, Theme.BodyStrong, new Rectangle(textX, S(12), textWidth, S(20)), Theme.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            var detail = Path.Length == 0 ? _description + "  Choose the folder first." : Path;
            TextRenderer.DrawText(g, detail, Theme.Caption, new Rectangle(textX, S(34), textWidth, S(18)), Path.Length == 0 ? Theme.TextTertiary : Theme.TextSecondary,
                TextFormatFlags.NoPadding | TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix);
        }

        private void OpenFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path}\"") { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                MessageBox.Show(FindForm(), ex.Message, "Open folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>Owner-drawn customer list: initials, name, folder and an Active badge.</summary>
    private sealed class CustomerList : ListBox
    {
        private string? _active;
        private int _hover = -1;

        public CustomerList()
        {
            Dock = DockStyle.Fill;
            BorderStyle = BorderStyle.None;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = S(60);
            IntegralHeight = false;
            BackColor = Theme.Surface;
            Font = Theme.Body;
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        }

        public void SetCustomers(IReadOnlyList<Customer> customers, string? active)
        {
            _active = active;
            BeginUpdate();
            Items.Clear();
            foreach (var customer in customers) Items.Add(customer);
            EndUpdate();
        }

        public void SetActive(string? name)
        {
            _active = name;
            Invalidate();
        }

        public int IndexOfName(string name)
        {
            for (var i = 0; i < Items.Count; i++)
                if (Items[i] is Customer c && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            var g = e.Graphics;
            using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, e.Bounds);
            if (e.Index < 0 || Items[e.Index] is not Customer customer) return;

            var selected = (e.State & DrawItemState.Selected) != 0;
            var r = new Rectangle(e.Bounds.X + S(4), e.Bounds.Y + S(2), e.Bounds.Width - S(8), e.Bounds.Height - S(4));
            if (selected)
            {
                Painting.FillRounded(g, Theme.AccentSubtle, r, S(6));
                Painting.FillRounded(g, Theme.Accent, new RectangleF(r.X, r.Y + S(16), S(3), r.Height - S(32)), S(1.5f));
            }
            else if (e.Index == _hover)
            {
                Painting.FillRounded(g, Theme.SurfaceHover, r, S(6));
            }

            var circle = new Rectangle(r.X + S(12), r.Y + (r.Height - S(34)) / 2, S(34), S(34));
            Painting.FillRounded(g, selected ? Theme.Accent : Theme.AccentSubtle, circle, S(17));
            TextRenderer.DrawText(g, Initials(customer.Name), Theme.CaptionStrong, circle, selected ? Theme.TextOnAccent : Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            var isDefault = Customer.IsAll(customer.Name);
            var isActive = string.Equals(customer.Name, _active, StringComparison.OrdinalIgnoreCase);
            var badgeWidth = 0;
            if (isActive)
            {
                const string text = "Active";
                badgeWidth = TextRenderer.MeasureText(text, Theme.CaptionStrong, Size.Empty, TextFormatFlags.NoPadding).Width + S(16);
                var badge = new RectangleF(r.Right - badgeWidth - S(10), r.Y + S(11), badgeWidth, S(20));
                Painting.FillRounded(g, Theme.SuccessSubtle, badge, S(10));
                TextRenderer.DrawText(g, text, Theme.CaptionStrong, Rectangle.Round(badge), Theme.Success,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }

            var x = circle.Right + S(12);
            TextRenderer.DrawText(g, customer.Name, Theme.BodyStrong, new Rectangle(x, r.Y + S(11), r.Right - x - badgeWidth - S(16), S(20)), Theme.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, (isDefault ? "Default" + (customer.RootFolder.Length > 0 ? "  ·  " : "") : string.IsNullOrWhiteSpace(customer.RootFolder) ? "No folder chosen" : "") + customer.RootFolder, Theme.Caption,
                new Rectangle(x, r.Y + S(32), r.Right - x - S(10), S(18)), Theme.TextTertiary, TextFormatFlags.NoPadding | TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix);
        }

        private static string Initials(string name)
        {
            var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => "?",
                1 => parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant(),
                _ => $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}"
            };
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var index = IndexFromPoint(e.Location);
            if (index != _hover) { _hover = index; Cursor = index >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }
    }
}
