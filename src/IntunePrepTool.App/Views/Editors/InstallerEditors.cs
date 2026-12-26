using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.App.Views.Editors;

internal sealed class MsixComponentEditor : SourceEditorBase
{
    private readonly Func<string, Task> _loadPackage;
    internal Task LoadPackageAsync(string path) => _loadPackage(path);

    public MsixComponentEditor(MsixComponent component, PackageProject project)
    {
        AddSection(Header(Icons.Package, "MSIX", component.Context == InstallContext.User
            ? "Install a trusted package for the signed-in user."
            : "Provision a trusted, license-free package for new users. Removal leaves existing user installations in place.", component, project));
        AddActionName(component, project);
        const string filter = "MSIX and Appx (*.msix, *.msixbundle, *.appx, *.appxbundle)|*.msix;*.msixbundle;*.appx;*.appxbundle";
        var package = InputFrame.ForText(out var file, component.PackagePath, multiline: true);
        package.Height = S(54);
        file.ScrollBars = ScrollBars.Vertical;
        file.ReadOnly = true;
        file.AccessibleName = "MSIX package path";
        AddSection(Field("Package", package));
        var buttons = Ui.Row(S(12));
        var select = new ModernButton("Browse package…");
        var reload = new ModernButton("Reload metadata");
        buttons.Controls.AddRange([select, reload]);
        AddSection(buttons);
        var info = Ui.Secondary("", FieldWidth);
        var feedback = Ui.Caption("", FieldWidth);
        AddSection(info);
        AddSection(feedback);
        var familyFrame = InputFrame.ForText(out var family, component.PackageFamilyName ?? "");
        family.AccessibleName = "Package family name";
        AddSection(Field("Package family name", familyFrame, "Used for detection and removal in this app's context."));
        var versionFrame = InputFrame.ForText(out var minimum, component.MinimumVersion ?? "", "e.g. 2.4.0.0");
        minimum.AccessibleName = "Minimum detected version";
        AddSection(Field("Minimum detected version", versionFrame, "This version or newer. Clear to detect any version of this family."));
        var updating = false;
        family.TextChanged += (_, _) =>
        {
            if (updating) return;
            component.PackageFamilyName = family.Text.Trim();
            project.MarkDirty();
        };
        minimum.TextChanged += (_, _) =>
        {
            if (updating) return;
            component.MinimumVersion = minimum.Text.Trim();
            project.MarkDirty();
        };
        var dependencyButtons = Ui.Row(S(6));
        var add = new ModernButton("Add dependencies…");
        var clear = new ModernButton("Clear list");
        dependencyButtons.Controls.AddRange([add, clear]);
        AddSection(dependencyButtons);
        var deps = InputFrame.ForText(out var list, multiline: true);
        list.ScrollBars = ScrollBars.Vertical;
        list.ReadOnly = true;
        AddSection(Field("Dependencies", deps, "Clearing this list leaves files in the editable source directory."));
        void RefreshPaths()
        {
            file.Text = component.PackagePath;
            list.Lines = component.DependencyPaths.ToArray();
            reload.Enabled = file.TextLength > 0;
            family.ReadOnly = component.Metadata != null;
            info.Text = component.Metadata is { } data
                ? $"{data.Name}   ·   {data.Version}   ·   {data.Architectures}\r\n{data.Publisher}"
                : "Browse a package to read its identity, or reload metadata for an existing file.";
            feedback.ForeColor = Theme.TextSecondary;
            feedback.Text = component.Metadata is { IsBundle: true } bundle && bundle.SuggestedMinimum(component.Context) == null
                ? "Bundle versions differ. Check the installed version before setting a minimum."
                : "";
            feedback.Visible = feedback.Text.Length > 0;
        }
        RefreshPaths();
        _loadPackage = async path =>
        {
            var previous = component.PackagePath;
            Enabled = false;
            feedback.ForeColor = Theme.TextSecondary;
            feedback.Text = "Reading package manifest…";
            feedback.Visible = true;
            try
            {
                var metadata = await Task.Run(() => MsixMetadata.Read(path));
                if (IsDisposed || component.PackagePath != previous || !project.Components.Contains(component)) return;
                updating = true;
                component.SelectPackage(path, metadata);
                family.Text = metadata.FamilyName;
                minimum.Text = component.MinimumVersion ?? "";
                RefreshPaths();
                project.MarkDirty();
                RefreshStatus();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (IsDisposed) return;
                feedback.ForeColor = Theme.Danger;
                feedback.Text = $"Could not read {Path.GetFileName(path)}. {ex.Message} Selection unchanged.";
            }
            finally
            {
                updating = false;
                if (!IsDisposed) Enabled = true;
            }
        };
        select.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = filter };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            await LoadPackageAsync(dialog.FileName);
        };
        reload.Click += async (_, _) => await LoadPackageAsync(component.PackagePath);
        add.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = filter, Multiselect = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            component.DependencyPaths = component.DependencyPaths.Union(dialog.FileNames, StringComparer.OrdinalIgnoreCase).ToList();
            RefreshPaths();
            project.MarkDirty();
        };
        clear.Click += (_, _) => { component.DependencyPaths.Clear(); RefreshPaths(); project.MarkDirty(); };
        AddSourceButtons(component, project, RefreshPaths);
        AddStatusSection(component.Validate);
        LayoutSections();
    }
}

internal sealed class PackageManagerEditor : EditorBase
{
    public PackageManagerEditor(PackageComponent component, PackageProject project)
    {
        AddSection(Header(Icons.For(component.Kind), component.Descriptor.DisplayName,
            "The package manager must be available on the target device. Detection checks the package ID and, when you enter a version, that this version or a newer one is installed.", component, project));
        AddActionName(component, project);
        if (component is WingetComponent w)
        {
            var source = new ModernComboBox { AccessibleName = "WinGet source" };
            source.Items.AddRange(["winget", "msstore"]);
            source.SelectedIndex = Enum.IsDefined(w.Source) ? (int)w.Source : -1;
            source.SelectedIndexChanged += (_, _) => { w.Source = (WingetSource)source.SelectedIndex; project.MarkDirty(); };
            AddSection(Field("Source", source));
            AddSearch("WinGet ID", () => w.Source == WingetSource.MsStore ? CatalogSource.Store : CatalogSource.Winget,
                w.PackageId, v => w.PackageId = v, w.Version, v => w.Version = v, w.DetectAnyVersion, v => w.DetectAnyVersion = v);
            AddSection(Field("Locale (optional)", BoundTextBox(w.Locale ?? "", v => w.Locale = v.Trim(), project, placeholder: "nl-NL")));
            AddSection(Ui.Secondary("The silent installation accepts source and package agreements. Check the vendor terms before running it.", S(500)));
        }
        else
        {
            var ch = (ChocolateyComponent)component;
            AddSearch("Chocolatey package ID", () => CatalogSource.Chocolatey,
                ch.PackageId, v => ch.PackageId = v, ch.Version, v => ch.Version = v, ch.DetectAnyVersion, v => ch.DetectAnyVersion = v);
            AddSection(Arguments("Package parameters (optional)", ch.Params ?? "", v => ch.Params = v, project,
                "Enter the value of --params."));
            AddSection(Ui.Secondary("Use a Scheduled task component for automatic updates.", S(500)));
            if (ch.AddWeeklyUpdateTask || ch.AddStartupUpdateTask)
            {
                var reset = new ModernButton("Clear legacy update options");
                reset.Click += (_, _) => { ch.AddWeeklyUpdateTask = ch.AddStartupUpdateTask = false; reset.Enabled = false; project.MarkDirty(); };
                AddSection(reset);
            }
        }
        AddStatusSection(component.Validate);
        LayoutSections();

        void AddSearch(string label, Func<CatalogSource> source, string id, Action<string> setId,
            string? version, Action<string> setVersion, bool any, Action<bool> setAny)
        {
            var input = BoundTextBox(id, v => setId(v.Trim()), project);
            var number = BoundTextBox(version ?? "", v => setVersion(v.Trim()), project);
            var find = new ModernButton("Search catalog…", ButtonVariant.Secondary, Icons.Search);
            AddSection(find);
            AddSection(Field(label, input));
            AddSection(Field("Version (optional)", number));
            var anyVersion = new ModernCheckBox("Detect any version, also an older one") { Checked = any, Margin = new Padding(0, 0, 0, S(12)) };
            anyVersion.CheckedChanged += (_, _) => { setAny(anyVersion.Checked); project.MarkDirty(); };
            var versionBox = number.Controls.OfType<TextBox>().Single();
            void Follow() => anyVersion.Enabled = versionBox.Text.Trim().Length > 0;
            versionBox.TextChanged += (_, _) => Follow();
            Follow();
            AddSection(anyVersion);
            find.Click += (_, _) =>
            {
                var box = input.Controls.OfType<TextBox>().Single();
                using var dialog = new PackageSearchForm(source(), true, box.Text);
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Selected is not { } item) return;
                box.Text = item.Id;
                number.Controls.OfType<TextBox>().Single().Text = dialog.PinVersion ? item.Version : "";
            };
        }
    }
}
