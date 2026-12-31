using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views.Editors;

/// <summary>
/// Picks the editor for a component. New types with no editor are marked as drafts.
/// </summary>
internal static class ComponentEditorFactory
{
    private static readonly Dictionary<ComponentKind, Func<PackageComponent, PackageProject, EditorBase>> Editors = new()
    {
        [ComponentKind.Msi] = (c, p) => new MsiComponentEditor((Core.Packaging.Components.MsiComponent)c, p),
        [ComponentKind.Msix] = (c, p) => new MsixComponentEditor((Core.Packaging.Components.MsixComponent)c, p),
        [ComponentKind.Winget] = (c, p) => new PackageManagerEditor(c, p),
        [ComponentKind.Chocolatey] = (c, p) => new PackageManagerEditor(c, p),
        [ComponentKind.Exe] = (c, p) => new ExeComponentEditor((Core.Packaging.Components.ExeComponent)c, p),
        [ComponentKind.FileFolder] = (c, p) => new FileFolderComponentEditor((Core.Packaging.Components.FileFolderComponent)c, p),
        [ComponentKind.Shortcut] = (c, p) => new ShortcutComponentEditor((Core.Packaging.Components.ShortcutComponent)c, p),
        [ComponentKind.Registry] = (c, p) => new RegistryComponentEditor((Core.Packaging.Components.RegistryComponent)c, p),
        [ComponentKind.PowerShellScript] = (c, p) => new PowerShellComponentEditor((Core.Packaging.Components.PowerShellScriptComponent)c, p),
        [ComponentKind.ScheduledTask] = (c, p) => new ScheduledTaskComponentEditor((Core.Packaging.Components.ScheduledTaskComponent)c, p),
    };

    public static string SelectionLabel(ComponentDescriptor descriptor) =>
        Editors.ContainsKey(descriptor.Kind) ? descriptor.DisplayName : $"{descriptor.DisplayName} (draft only)";

    public static EditorBase Create(PackageComponent component, PackageProject project) =>
        Editors.TryGetValue(component.Kind, out var factory)
            ? factory(component, project)
            : new GeneralComponentEditor(component, project);
}

/// <summary>Common fields for every component plus a preview of the settings that will be added.</summary>
internal sealed class GeneralComponentEditor : EditorBase
{
    public GeneralComponentEditor(PackageComponent component, PackageProject project)
    {
        var descriptor = component.Descriptor;

        AddSection(Header(Icons.For(component.Kind), descriptor.DisplayName, descriptor.Description,
            component, project));
        if (descriptor.HintFor(component.Context) is { } hint)
            AddSection(Paragraph($"In the {component.Context.DisplayName()} app: {hint}", Theme.TextTertiary, Theme.Caption));

        AddSection(SubHeading("Status"));
        AddStatusSection(component.Validate);

        AddSection(SubHeading("General"));
        AddSection(Field("Display name", BoundTextBox(component.DisplayName, v => component.DisplayName = v, project, placeholder: descriptor.DisplayName),
            "Shown in the package editor and in log lines."));
        AddSection(Field("Notes", BoundTextBox(component.Notes, v => component.Notes = v, project, multiline: true)));

        AddSection(SubHeading($"{descriptor.DisplayName} settings"));
        AddSection(Paragraph("You can save this draft. Remove this action before generating scripts or building this app. Planned settings include the following."));
        foreach (var setting in descriptor.PlannedSettings)
        {
            var row = Ui.Row(S(2));
            row.Controls.Add(Ui.Text("•", Theme.BodyStrong, Theme.Accent).With(l => l.Margin = new Padding(S(4), 0, S(8), 0)));
            row.Controls.Add(Ui.Text(setting, Theme.Body, Theme.Text));
            AddSection(row);
        }

        LayoutSections();
    }
}

/// <summary>Shared package details and app order.</summary>
internal sealed class PackageDetailsEditor : EditorBase
{
    public PackageDetailsEditor(PackageProject project, IEnumerable<string> customers)
    {
        AddSection(Header(Icons.Package, "Package details",
            project.HasMultipleApps ? $"Multi package — creates {project.Targets.Count} Win32 apps." : $"Simple package — {project.LayoutDescription}.",
            Theme.Accent, Theme.AccentSubtle));

        AddSection(SubHeading("Status"));
        AddStatusSection(() => project.Validate().Where(i => i.ComponentId is null));

        AddSection(SubHeading("General"));
        AddSection(Field("Package name", BoundTextBox(project.Name, v => project.Name = v, project),
            project.HasMultipleApps ? "The Win32 apps are named after the package unless you give them their own name." : "Name of the app in Intune."));
        AddSection(Field("Version", BoundTextBox(project.Version, v => project.Version = v, project)));
        AddSection(Field("Publisher", BoundTextBox(project.Publisher, v => project.Publisher = v, project)));

        var customer = new ModernComboBox(editable: true) { Text = project.CustomerName ?? Core.Customers.Customer.AllName };
        customer.Items.AddRange([Core.Customers.Customer.AllName, .. customers]);
        customer.TextChanged += (_, _) =>
        {
            project.CustomerName = Core.Customers.Customer.Named(customer.Text);
            project.MarkDirty();
        };
        AddSection(Field("Customer", customer, $"{Core.Customers.Customer.AllName}: one package for all your tenants, without the name of a customer on devices."));
        AddSection(LogoField(project));

        AddSection(SubHeading("Win32 apps"));
        AddSection(Paragraph("One app = a simple package; add apps to make it a multi package. The order is the install order; an app can depend " +
            "on apps above it. Select an app in the structure to change its name, variant and dependencies.", Theme.TextSecondary, Theme.Caption));
        AddSection(new AppOrderList(project));

        LayoutSections();
    }

    private Control LogoField(PackageProject project)
    {
        var row = Ui.Row();
        var preview = new PictureBox
        {
            Size = new Size(S(72), S(72)), BackColor = Theme.SurfaceSubtle, SizeMode = PictureBoxSizeMode.Zoom,
            AccessibleName = "Company Portal logo preview", Margin = new Padding(0, 0, S(14), 0)
        };
        preview.Disposed += (_, _) => preview.Image?.Dispose();
        var actions = Ui.Stack();
        var buttons = Ui.Row(S(6));
        var choose = new ModernButton("Choose logo…");
        var remove = new ModernButton("Remove", ButtonVariant.Subtle);
        var info = Ui.Caption("", S(365));
        buttons.Controls.AddRange([choose, remove]);
        actions.Controls.AddRange([buttons, info]);
        row.Controls.AddRange([preview, actions]);
        void ShowLogo(byte[]? png)
        {
            Bitmap? bitmap = null;
            if (png != null)
            {
                using var stream = new MemoryStream(png);
                using var image = Image.FromStream(stream);
                bitmap = new Bitmap(image);
            }
            preview.Image?.Dispose();
            preview.Image = bitmap;
            choose.Text = bitmap == null ? "Choose logo…" : "Replace logo…";
            remove.Visible = bitmap != null;
            info.Text = bitmap == null ? "JPG, PNG or WebP. Saved as PNG with the package." :
                $"logo.png    ·    {bitmap.Width} × {bitmap.Height} px";
        }
        try { ShowLogo(project.CompanyPortalLogoPng); }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException)
        {
            info.Text = "Invalid image. Replace or remove the logo.";
        }
        choose.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Choose Company Portal logo",
                Filter = "App logos (*.jpg, *.jpeg, *.png, *.webp)|*.jpg;*.jpeg;*.png;*.webp"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var file = dialog.FileName;
            buttons.Enabled = false;
            try
            {
                var bytes = await Task.Run(() => PortalLogo.Import(file));
                if (IsDisposed) return;
                ShowLogo(bytes);
                project.CompanyPortalLogoPng = bytes;
                project.MarkDirty();
            }
            catch (Exception ex)
            {
                if (!IsDisposed) MessageBox.Show(this, ex.Message, "Company Portal logo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { if (!buttons.IsDisposed) buttons.Enabled = true; }
        };
        remove.Click += (_, _) =>
        {
            ShowLogo(null);
            project.CompanyPortalLogoPng = null;
            project.MarkDirty();
        };
        return Field("Company Portal logo (optional)", row);
    }
}

/// <summary>One Win32 app of the package: name, bitness, dependencies and component order.</summary>
internal sealed class Win32AppEditor : EditorBase
{
    public Win32AppEditor(PackageProject project, AppTarget target)
    {
        var context = target.Context;
        var app = project.GetWin32Apps().First(a => a.Target == target);
        var bitness = target.Architecture == PackageArchitecture.X64
            ? " Runs as a 64-bit process and requires 64-bit Windows."
            : " Runs as a 32-bit process (WOW6432Node, Program Files (x86)) on 32-bit and 64-bit Windows.";

        AddSection(Header(Icons.For(context), target.DisplayName(project.ShowArchitecture),
            (context == InstallContext.System
                ? "Installed by Intune as SYSTEM: HKLM, Program Files, public desktop and machine scheduled tasks."
                : "Installed by Intune as the signed-in user: HKCU, the user profile and user shortcuts. The user must be signed in.") + bitness,
            Theme.ContextColor(context), Theme.ContextSubtle(context)));

        AddSection(SubHeading("Win32 app"));
        var variant = new ModernComboBox { Width = S(260), AccessibleName = "Variant" };
        var choices = PackageProject.AllVariants.Select(v => v == target.Variant ? target : v.NextAvailable(project.Targets)).ToList();
        foreach (var choice in choices) variant.Items.Add($"{choice.Context.DisplayName()}  ·  {choice.Architecture.DisplayName()}{choice.Suffix}");
        variant.SelectedIndex = choices.IndexOf(target);
        variant.SelectedIndexChanged += (_, _) =>
        {
            var to = choices[variant.SelectedIndex];
            if (to == target) return;
            try
            {
                project.ChangeAppTarget(target, to);
            }
            catch (InvalidOperationException ex)
            {
                MessageBox.Show(this, ex.Message, "Change variant", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                variant.SelectedIndex = choices.IndexOf(target);
            }
        };
        AddSection(Field("Variant", variant, "System or User, 32-bit or 64-bit. The components and the source folder move along. Build and test again afterwards: an EXE is then detected with a marker until you test its installation again."));

        var restart = new ModernComboBox { Width = S(360), AccessibleName = "Device restart behavior" };
        var behaviors = Enum.GetValues<RestartBehavior>();
        foreach (var behavior in behaviors) restart.Items.Add(behavior.DisplayName());
        restart.SelectedIndex = Array.IndexOf(behaviors, project.FindApp(target)?.RestartBehavior ?? RestartBehavior.BasedOnReturnCode);
        restart.SelectedIndexChanged += (_, _) =>
        {
            if (project.FindApp(target) is not { } entry) return;
            entry.RestartBehavior = behaviors[restart.SelectedIndex];
            project.MarkDirty();
        };
        AddSection(Field("Device restart behavior (Intune)", restart,
            "\"Intune will force a mandatory device restart\" restarts the device after a successful installation. Saved in the package and used by the upload."));
        if (project.HasMultipleApps)
        {
            var name = project.FindApp(target)?.Name ?? string.Empty;
            AddSection(Field("App name in Intune",
                BoundTextBox(name, v => project.FindApp(target)!.Name = string.IsNullOrWhiteSpace(v) ? null : v.Trim(), project,
                    placeholder: project.DefaultAppName(target)),
                "Leave empty to use the default name."));
        }
        else
        {
            AddSection(Facts(("App name in Intune", app.DisplayName)));
        }

        var entryForDescription = project.FindApp(target)!;
        var description = BoundTextBox(app.CompanyPortalDescription,
            value => entryForDescription.CompanyPortalDescription = value, project, multiline: true);
        var text = description.Controls.OfType<TextBox>().Single();
        text.AccessibleName = "Description (Company Portal)";
        text.ScrollBars = ScrollBars.Vertical;
        AddSection(Field(text.AccessibleName, description, "Only for this Win32 app. Leave empty to use its Intune name."));

        AddSection(Facts(
            ("Install behavior", app.InstallBehavior),
            ("Bitness", $"{target.Architecture.DisplayName()}  ·  requirement: {app.ArchitectureRequirement}"),
            ("Editable source", project.SourceFolderFor(target) ?? "Create a package directory in the component editor."),
            ("Generated source", $"<package folder>.build\\<time>\\{app.SourceFolderName}\\source"),
            ("Output", $"<package folder>.build\\<time>\\{app.SourceFolderName}\\output\\install.intunewin"),
            ("Last .intunewin", project.FindApp(target)?.LastIntuneWin is { } last
                ? $"{last}  ({project.FindApp(target)!.LastBuildUtc?.ToLocalTime():g}){UI.PathProbe.File(last) switch { true => string.Empty, false => "  – file not found", null => "  – location does not respond" }}"
                : "Not built yet (Build → 4 Create .intunewin)")));

        AddSection(SubHeading("Intune commands"));
        AddSection(Paragraph(target.Architecture == PackageArchitecture.X64
            ? "Intune starts commands as a 32-bit process. Sysnative starts the 64-bit Windows PowerShell, so this app runs as 64-bit."
            : "Intune starts commands as a 32-bit process, so System32 here is the 32-bit Windows PowerShell and this app runs as 32-bit.",
            Theme.TextSecondary, Theme.Caption));
        AddSection(CommandField("Install command", app.InstallCommand));
        AddSection(CommandField("Uninstall command", app.UninstallCommand));
        AddSection(SubHeading("Detection"));
        AddSection(Paragraph("install.ps1 registers the package version after everything has succeeded. detection.ps1 checks that version first and then every action of this app.",
            Theme.TextSecondary, Theme.Caption));
        var comparable = Core.Building.PackageRegistration.CanCompare(project.Version);
        var versionRule = new ModernComboBox { Width = S(360), AccessibleName = "Version detection" };
        versionRule.Items.AddRange([$"Exactly version {project.Version}", $"Version {project.Version} or newer"]);
        versionRule.SelectedIndex = app.DetectNewerVersion ? 1 : 0;
        versionRule.SelectedIndexChanged += (_, _) =>
        {
            if (project.FindApp(target) is not { } entry) return;
            entry.DetectNewerVersion = versionRule.SelectedIndex == 1;
            project.MarkDirty();
        };
        AddSection(Field("Package version", versionRule, comparable
            ? "\"Exactly\" is the safe choice when a newer version replaces this app with supersedence."
            : "This version is not a number like 1.2.3, so detection always checks for exactly this text."));
        AddSection(Facts(("Registry key", Core.Building.PackageRegistration.DisplayPath(project, app)), ("Value", $"Version = {project.Version}"),
            ("Detection script", app.RunDetectionAs32Bit
            ? "detection.ps1  ·  run as 32-bit process on 64-bit clients: Yes"
            : "detection.ps1  ·  run as 32-bit process on 64-bit clients: No")));
        AddSection(Paragraph("The scripts also check their own bitness and restart in the right Windows PowerShell if the command is changed.",
            Theme.TextTertiary, Theme.Caption));

        if (project.HasMultipleApps)
        {
            AddSection(SubHeading("Dependencies"));
            var earlier = project.Apps.TakeWhile(a => a.Target != target).Select(a => a.Target).ToList();
            if (earlier.Count == 0)
            {
                AddSection(Paragraph("This app installs first. To let it depend on another app, move it down under Package details → Win32 apps.",
                    Theme.TextTertiary, Theme.Caption));
            }
            else
            {
                AddSection(Paragraph("Intune installs the checked apps first (dependency with automatic install).", Theme.TextSecondary, Theme.Caption));
                var current = project.DependenciesOf(target);
                foreach (var other in earlier)
                {
                    var box = new ModernCheckBox($"{project.AppName(other)}   ({other.DisplayName(project.ShowArchitecture)})")
                    {
                        Checked = current.Contains(other),
                        Margin = new Padding(0, S(2), 0, S(2)),
                        AccessibleName = $"Depends on {project.AppName(other)}"
                    };
                    box.CheckedChanged += (_, _) => project.SetDependency(target, other, box.Checked);
                    AddSection(box);
                }
            }
        }

        AddSection(SubHeading("Install order"));
        if (app.Components.Count == 0)
            AddSection(Paragraph("No components yet. Use Add component to add one."));

        var step = 1;
        foreach (var component in app.Components)
        {
            var row = Ui.Row(S(6));
            var n = step++;
            var badge = new Panel { Size = new Size(S(26), S(26)), BackColor = Color.Transparent, Margin = new Padding(0, 0, S(10), 0) };
            badge.Paint += (_, e) =>
            {
                Painting.FillRounded(e.Graphics, Theme.ContextSubtle(context), new RectangleF(0, 0, S(25), S(25)), S(13));
                TextRenderer.DrawText(e.Graphics, n.ToString(), Theme.CaptionStrong, new Rectangle(0, 0, S(26), S(26)), Theme.ContextColor(context),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            };
            row.Controls.Add(badge);
            row.Controls.Add(Ui.Text(component.Title, Theme.Body, Theme.Text).With(l => l.Margin = new Padding(0, S(4), 0, 0)));
            AddSection(row);
        }
        AddSection(Paragraph("Change the order with the arrows in the list. Uninstall runs in reverse order.", Theme.TextTertiary, Theme.Caption));

        LayoutSections();
    }

    /// <summary>Read-only command with a copy button.</summary>
    private Control CommandField(string label, string command)
    {
        var row = Ui.Row(S(6));
        var frame = InputFrame.ForText(out var box, command);
        box.ReadOnly = true;
        box.Font = Theme.Mono;
        box.AccessibleName = label;
        frame.Width = FieldWidth + S(100);
        var copy = new ModernButton("Copy", ButtonVariant.Secondary, Icons.Copy) { Margin = new Padding(S(8), 0, 0, 0) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(command); copy.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { copy.Text = "Copy failed"; }
        };
        row.Controls.Add(frame);
        row.Controls.Add(copy);
        return Field(label, row);
    }

    private static Control Facts(params (string Label, string Value)[] facts)
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Color.Transparent, Margin = new Padding(0, S(4), 0, S(8)) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(170)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (label, value) in facts)
        {
            grid.Controls.Add(Ui.Text(label, Theme.Body, Theme.TextSecondary));
            grid.Controls.Add(Ui.Text(value, Theme.Body, Theme.Text, S(460)));
        }
        return grid;
    }
}

/// <summary>The Win32 apps of a package in install order, with up/down buttons and their dependencies.</summary>
internal sealed class AppOrderList : FlowLayoutPanel
{
    private readonly PackageProject _project;

    public AppOrderList(PackageProject project)
    {
        _project = project;
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoSize = true;
        BackColor = Color.Transparent;
        Margin = new Padding(0, S(4), 0, S(8));
        Rebuild();
    }

    private void Rebuild()
    {
        SuspendLayout();
        foreach (var control in Controls.Cast<Control>().ToList()) control.Dispose();
        Controls.Clear();

        var apps = _project.GetWin32Apps();
        for (var i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 5, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, S(6)) };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(38)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(400)));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var n = i + 1;
            var context = app.Context;
            var badge = new Panel { Size = new Size(S(28), S(28)), BackColor = Color.Transparent, Margin = new Padding(0, S(4), S(8), 0) };
            badge.Paint += (_, e) =>
            {
                Painting.FillRounded(e.Graphics, Theme.ContextSubtle(context), new RectangleF(0, 0, S(27), S(27)), S(14));
                TextRenderer.DrawText(e.Graphics, n.ToString(), Theme.CaptionStrong, new Rectangle(0, 0, S(28), S(28)), Theme.ContextColor(context),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            };

            var text = Ui.Stack();
            text.Controls.Add(Ui.Text(app.DisplayName, Theme.BodyStrong, Theme.Text, S(420)));
            var depends = app.DependsOn.Count == 0 ? "No dependencies" : "After: " + string.Join(", ", app.DependsOn.Select(_project.AppName));
            text.Controls.Add(Ui.Caption($"{app.Target.DisplayName(_project.ShowArchitecture)}  ·  {depends}", S(420)));

            var target = app.Target;
            var up = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Up) { Enabled = i > 0, AccessibleName = $"Move {app.DisplayName} up" };
            var down = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Down) { Enabled = i < apps.Count - 1, AccessibleName = $"Move {app.DisplayName} down" };
            up.Click += (_, _) => MoveApp(target, -1);
            down.Click += (_, _) => MoveApp(target, +1);

            var remove = new ModernButton(string.Empty, ButtonVariant.Subtle, Icons.Delete) { Enabled = apps.Count > 1, AccessibleName = $"Remove {app.DisplayName}" };
            remove.Click += (_, _) => RemoveApp(target);

            row.Controls.Add(badge, 0, 0);
            row.Controls.Add(text, 1, 0);
            row.Controls.Add(up, 2, 0);
            row.Controls.Add(down, 3, 0);
            row.Controls.Add(remove, 4, 0);
            Controls.Add(row);
        }

        {
            var add = new ModernButton("Add Win32 app", ButtonVariant.Secondary, Icons.Add) { Margin = new Padding(0, S(6), 0, 0) };
            add.Click += (_, _) =>
            {
                var menu = new ContextMenuStrip { Renderer = Theme.CreateMenuRenderer(), Font = Theme.Body };
                menu.Items.AddRange(Shell.ComponentMenuFactory.AddAppItems(_project,
                    variant => { _project.AddApp(variant); BeginInvoke(Rebuild); }).ToArray());
                menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
                menu.Show(add, new Point(0, add.Height + S(4)));
            };
            Controls.Add(add);
        }
        ResumeLayout();
    }

    private void RemoveApp(AppTarget target)
    {
        var count = _project.GetComponents(target).Count();
        var page = new TaskDialogPage
        {
            Caption = "Remove Win32 app",
            Heading = $"Remove {_project.AppName(target)}?",
            Text = count == 0 ? "The app has no components." : $"Its {count} component(s) are removed as well.",
            Icon = TaskDialogIcon.Warning,
            Buttons = { TaskDialogButton.Yes, TaskDialogButton.No },
            DefaultButton = TaskDialogButton.No
        };
        if (TaskDialog.ShowDialog(this, page) != TaskDialogButton.Yes) return;
        _project.RemoveApp(target);
        BeginInvoke(Rebuild);
    }

    private void MoveApp(AppTarget target, int direction)
    {
        if (_project.MoveApp(target, direction))
            BeginInvoke(Rebuild); // the clicked button is disposed by Rebuild, so leave its click handler first
    }
}
