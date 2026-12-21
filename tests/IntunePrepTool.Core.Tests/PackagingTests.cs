using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Wizard;

namespace IntunePrepTool.Core.Tests;

public class ComponentCatalogTests
{
    [Fact]
    public void Every_component_kind_is_in_the_catalog()
    {
        foreach (var kind in Enum.GetValues<ComponentKind>())
            Assert.Equal(kind, ComponentCatalog.Get(kind).Kind);
    }

    [Fact]
    public void Factories_create_the_matching_type()
    {
        foreach (var descriptor in ComponentCatalog.All)
            Assert.Equal(descriptor.Kind, descriptor.Factory().Kind);
    }

    [Theory]
    [InlineData(ComponentKind.Chocolatey, InstallContext.User)]
    public void System_only_components_cannot_be_created_in_user_context(ComponentKind kind, InstallContext context)
    {
        Assert.Throws<InvalidOperationException>(() => ComponentCatalog.Create(kind, context));
    }
}

public class PackageProjectTests
{
    [Fact]
    public void Components_are_ordered_system_first_then_by_install_order()
    {
        var project = new PackageProject { Name = "Test", ContextMode = PackageContextMode.SystemAndUser };
        project.AddComponent(ComponentKind.Shortcut, InstallContext.User);
        project.AddComponent(ComponentKind.Registry, InstallContext.System);
        project.AddComponent(ComponentKind.Msi, InstallContext.System);

        Assert.Equal(
            [ComponentKind.Msi, ComponentKind.Registry, ComponentKind.Shortcut],
            project.Components.Select(c => c.Kind));
        Assert.Equal(InstallContext.User, project.Components[^1].Context);
    }

    [Fact]
    public void Cannot_add_user_component_to_system_package()
    {
        var project = new PackageProject { ContextMode = PackageContextMode.System };
        Assert.Throws<InvalidOperationException>(() => project.AddComponent(ComponentKind.Registry, InstallContext.User));
    }

    [Fact]
    public void Move_stays_within_context()
    {
        var project = new PackageProject { ContextMode = PackageContextMode.SystemAndUser };
        var msi = project.AddComponent(ComponentKind.Msi, InstallContext.System);
        var reg = project.AddComponent(ComponentKind.Registry, InstallContext.System);
        var userReg = project.AddComponent(ComponentKind.Registry, InstallContext.User);

        Assert.True(project.MoveComponent(reg, -1));
        Assert.Equal([reg, msi, userReg], project.Components);
        Assert.False(project.MoveComponent(msi, +1)); // would cross into the User part
        Assert.False(project.MoveComponent(userReg, -1));
    }

    [Fact]
    public void New_components_report_missing_configuration()
    {
        var project = new PackageProject { Name = "Test", ContextMode = PackageContextMode.System };
        project.AddComponent(ComponentKind.Msi, InstallContext.System);

        Assert.Contains(project.Validate(), i => i.Severity == ValidationSeverity.Error && i.Message.Contains("MSI file"));
    }

    [Fact]
    public void Changes_mark_project_dirty_and_raise_event()
    {
        var project = new PackageProject();
        var raised = 0;
        project.Changed += (_, _) => raised++;

        project.AddComponent(ComponentKind.Winget, InstallContext.System);

        Assert.True(project.IsDirty);
        Assert.Equal(1, raised);
    }
}

public class PackageWizardStateTests
{
    private static readonly AppTarget SystemX86 = new(InstallContext.System, PackageArchitecture.X86);
    private static readonly AppTarget SystemX64 = new(InstallContext.System, PackageArchitecture.X64);
    private static readonly AppTarget UserX86 = new(InstallContext.User, PackageArchitecture.X86);
    private static readonly AppTarget UserX64 = new(InstallContext.User, PackageArchitecture.X64);

    private static PackageWizardState Multi(params AppTarget[] targets)
    {
        var state = new PackageWizardState { MultiMode = true, Name = "App" };
        state.SetMultiTargets(targets);
        return state;
    }

    [Fact]
    public void Simple_mode_defaults_to_system_32_bit()
    {
        var state = new PackageWizardState();
        Assert.False(state.MultiMode);
        Assert.Equal([SystemX86], state.Targets);
    }

    [Fact]
    public void Multi_mode_requires_a_component_in_every_app()
    {
        var state = Multi(SystemX86, UserX64);
        state.SetSelected(ComponentKind.Msi, SystemX86, true);

        Assert.Single(state.ValidateComponents());

        state.SetSelected(ComponentKind.Registry, UserX64, true);
        Assert.Empty(state.ValidateComponents());
    }

    [Fact]
    public void Multi_mode_needs_at_least_one_app()
    {
        Assert.NotEmpty(Multi().ValidateApps());
        Assert.Empty(Multi(UserX86).ValidateApps());
    }

    [Fact]
    public void Unsupported_selection_is_ignored()
    {
        var state = new PackageWizardState { SimpleTarget = UserX64 };
        state.SetSelected(ComponentKind.Chocolatey, UserX64, true);
        Assert.Empty(state.Selections);
    }

    [Fact]
    public void Switching_to_another_variant_prunes_selections()
    {
        var state = Multi(SystemX86, UserX86);
        state.SetSelected(ComponentKind.Registry, SystemX86, true);
        state.SetSelected(ComponentKind.Registry, UserX86, true);

        state.MultiMode = false;
        state.SimpleTarget = UserX86;
        state.PruneSelections();

        Assert.Equal([new ComponentSelection(ComponentKind.Registry, UserX86)], state.Selections);
    }

    [Fact]
    public void Build_project_creates_apps_in_the_chosen_order_with_default_dependency()
    {
        var state = new PackageWizardState { MultiMode = true, Name = " Contoso App ", Version = "2.1", UserAppDependsOnSystemApp = true };
        state.SetMultiTargets([SystemX86, UserX86, SystemX64]);
        state.SetSelected(ComponentKind.Registry, SystemX86, true);
        state.SetSelected(ComponentKind.Msi, SystemX86, true);
        state.SetSelected(ComponentKind.Shortcut, UserX86, true);
        state.SetSelected(ComponentKind.Exe, SystemX64, true);

        var project = state.BuildProject();

        Assert.Equal("Contoso App", project.Name);
        Assert.Equal([SystemX86, UserX86, SystemX64], project.Targets);
        Assert.Equal([SystemX86], project.DependenciesOf(UserX86));
        Assert.Equal("Contoso App (User 32-bit)", project.AppName(UserX86));
        Assert.Equal("Contoso App (System 64-bit)", project.AppName(SystemX64));
        Assert.Equal([ComponentKind.Msi, ComponentKind.Registry, ComponentKind.Shortcut, ComponentKind.Exe], project.Components.Select(c => c.Kind));
        Assert.True(project.IsDirty);
    }

    [Fact]
    public void Simple_project_uses_the_package_name()
    {
        var state = new PackageWizardState { Name = "Reader" };
        state.SetSelected(ComponentKind.Msi, SystemX86, true);
        var project = state.BuildProject();
        Assert.Equal("Reader", Assert.Single(project.GetWin32Apps()).DisplayName);
        Assert.Equal(PackageArchitecture.X86, project.Components.Single().Architecture);
    }

    [Fact]
    public void App_names_must_be_unique()
    {
        var state = Multi(SystemX86, UserX86);
        state.SetAppName(UserX86, "app (system 32-bit)");
        Assert.Contains(state.ValidateDetails(), e => e.Contains("its own name"));
    }

    [Fact]
    public void Name_with_invalid_folder_characters_is_rejected()
    {
        var state = new PackageWizardState { Name = "App: v1" };
        Assert.NotEmpty(state.ValidateDetails());
    }
}

public class Win32AppTests
{
    [Fact]
    public void System_and_user_package_produces_two_win32_apps_with_dependency()
    {
        var project = new PackageProject { Name = "Contoso", Version = "1.0", ContextMode = PackageContextMode.SystemAndUser };
        project.AddComponent(ComponentKind.Msi, InstallContext.System);
        project.AddComponent(ComponentKind.Registry, InstallContext.User);

        var apps = project.GetWin32Apps();

        Assert.Equal(2, apps.Count);
        Assert.Equal(("Contoso (System 64-bit)", "System", "System x64"), (apps[0].DisplayName, apps[0].InstallBehavior, apps[0].SourceFolderName));
        Assert.Empty(apps[0].DependsOn);
        Assert.Equal(("Contoso (User 64-bit)", "User"), (apps[1].DisplayName, apps[1].InstallBehavior));
        Assert.Equal([apps[0].Target], apps[1].DependsOn);
        Assert.Equal(ComponentKind.Registry, Assert.Single(apps[1].Components).Kind);
    }

    [Fact]
    public void Single_context_package_uses_package_name_and_no_dependency()
    {
        var project = new PackageProject { Name = "Contoso", ContextMode = PackageContextMode.User };
        project.AddComponent(ComponentKind.Shortcut, InstallContext.User);

        var app = Assert.Single(project.GetWin32Apps());
        Assert.Equal("Contoso", app.DisplayName);
        Assert.Empty(app.DependsOn);
    }
}

public class SerializerTests
{
    [Fact]
    public void Project_round_trips_with_component_types()
    {
        var project = new PackageProject { Name = "Contoso", Version = "1.0", ContextMode = PackageContextMode.SystemAndUser };
        var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, InstallContext.System);
        msi.MsiPath = @"C:\Source\contoso.msi";
        var reg = (RegistryComponent)project.AddComponent(ComponentKind.Registry, InstallContext.User);
        reg.Entries.Add(new RegistryEntry { KeyPath = @"SOFTWARE\Contoso", ValueName = "Theme", Value = "Dark" });

        var json = PackageProjectSerializer.Serialize(project);
        var loaded = PackageProjectSerializer.Deserialize(json);

        Assert.Equal(project.Components.Select(c => (c.Kind, c.Context, c.Id)), loaded.Components.Select(c => (c.Kind, c.Context, c.Id)));
        Assert.Equal(@"C:\Source\contoso.msi", Assert.IsType<MsiComponent>(loaded.Components[0]).MsiPath);
        Assert.Equal("HKCU", Assert.IsType<RegistryComponent>(loaded.Components[1]).Hive);
        Assert.Contains("\"$kind\": \"msi\"", json);
    }

    [Fact]
    public void Save_and_load_clear_dirty_flag()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ipt-{Guid.NewGuid():N}{PackageProject.FileExtension}");
        try
        {
            var project = new PackageProject { Name = "Saved" };
            project.AddComponent(ComponentKind.Winget, InstallContext.System);

            PackageProjectSerializer.Save(project, path);
            Assert.False(project.IsDirty);

            var loaded = PackageProjectSerializer.Load(path);
            Assert.Equal(path, loaded.FilePath);
            Assert.False(loaded.IsDirty);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class CatalogTests
{
    [Fact]
    public void Each_category_appears_as_one_block_so_menus_show_one_heading()
    {
        var categories = ComponentCatalog.All.Select(d => d.Category).ToList();
        var blocks = categories.Where((c, i) => i == 0 || categories[i - 1] != c).ToList();
        Assert.Equal(blocks.Distinct().Count(), blocks.Count);
    }

    [Fact]
    public void Scheduled_tasks_still_install_after_building_blocks()
    {
        Assert.True(ComponentCatalog.Get(ComponentKind.ScheduledTask).InstallOrder > ComponentCatalog.Get(ComponentKind.FileFolder).InstallOrder);
    }
}
