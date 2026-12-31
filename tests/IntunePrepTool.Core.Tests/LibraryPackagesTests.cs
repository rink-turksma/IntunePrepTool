using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.Core.Tests;

public sealed class LibraryPackagesTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ipt library add ");
    private readonly LibraryLocation _library;
    private string Root => _library.Folder;

    public LibraryPackagesTests()
    {
        var root = _temp.CreateSubdirectory("Library").FullName;
        _library = new(root, LibraryStore.CreateLocal(root).LibraryId, LibraryMode.Local);
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_temp.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A System app with an MSI, a transform and a folder, and a User app with a linked script that depends on it.</summary>
    private string Package(string name = "Editor", string version = "3.2")
    {
        var project = new PackageProject { Name = name, Version = version, Publisher = "Contoso", CustomerName = "Fabrikam", CompanyPortalLogoPng = [1, 2, 3] };
        var system = new AppTarget(InstallContext.System, PackageArchitecture.X64);
        project.Apps.Add(new PackageApp { Key = system.Key });
        var user = project.AddApp(new AppTarget(InstallContext.User, PackageArchitecture.X64)).Target;
        var source = $"{name}/{name}.sources/System x64/source";
        var msi = (MsiComponent)project.AddComponent(ComponentKind.Msi, system);
        msi.MsiPath = Write($"{source}/setup.msi", "installer");
        msi.MstPath = Write("elsewhere/settings.mst", "transform");
        msi.ProductCode = "{11111111-1111-1111-1111-111111111111}";
        Write($"{source}/data/deep/config.ini", "settings");
        var files = (FileFolderComponent)project.AddComponent(ComponentKind.FileFolder, system);
        files.Items.Add(new() { SourcePath = "data", DestinationPath = @"%ProgramData%\Contoso\data" });
        var script = (PowerShellScriptComponent)project.AddComponent(ComponentKind.PowerShellScript, user);
        script.InstallScriptPath = Write("elsewhere/profile.ps1", "Write-Output 'profile'");
        project.SetSourceFolder(system, Path.Combine(_temp.FullName, source.Replace('/', Path.DirectorySeparatorChar)));
        project.FindApp(system)!.LastIntuneWin = Path.Combine(_temp.FullName, "old.intunewin");
        project.FindApp(system)!.LastBuildUtc = DateTime.UtcNow;
        project.FindApp(system)!.IntuneAppIds["North"] = "app-1";
        project.FindApp(system)!.Assignments["North"] = [new AppAssignment { Target = AssignmentTargetKind.AllDevices }];
        var file = Path.Combine(_temp.FullName, name, name + ".iptpkg");
        PackageProjectSerializer.Save(project, file);
        return file;
    }

    private Dictionary<string, string> Tree(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetFileName(f) != ".write.lock")
        .ToDictionary(f => Path.GetRelativePath(folder, f), f => $"{File.GetLastWriteTimeUtc(f):O} {Convert.ToHexString(File.ReadAllBytes(f))}");

    private LibrarySnapshot Open() => LibraryStore.Open(Root, _library.LibraryId, LibraryMode.Local);

    [Fact]
    public void Adds_every_app_with_its_sources_and_leaves_the_original_alone()
    {
        var file = Package();
        var before = Tree(Path.GetDirectoryName(file)!);
        var version = LibraryPackages.Add(_library, file, null);
        Assert.Equal(before, Tree(Path.GetDirectoryName(file)!));

        var library = Open();
        Assert.Equal(1, library.Revision);
        Assert.Equal(new LibraryEntry(version.PackageId, "Editor", "3.2", "Contoso"), Assert.Single(library.Summaries.Values));
        Assert.Equal(version, Assert.Single(library.Versions));

        // Everything still works after the originals are gone and the library has moved.
        Directory.Delete(Path.GetDirectoryName(file)!, true);
        Directory.Delete(Path.Combine(_temp.FullName, "elsewhere"), true);
        var moved = Path.Combine(_temp.FullName, "Moved");
        Directory.Move(Root, moved);
        library = LibraryStore.Open(moved, _library.LibraryId, LibraryMode.Local);
        Assert.DoesNotContain(_temp.FullName, File.ReadAllText(Path.Combine(LibraryStore.VersionFolder(moved, version.VersionId), LibraryPackages.PackageFile)));

        var project = LibraryPackages.Read(library, version.VersionId);
        Assert.Empty(LibraryPackages.Problems(project));
        Assert.Equal(["System-x64", "User-x64"], project.Apps.Select(a => a.Key));
        Assert.Equal(["System-x64"], project.Apps[1].DependsOn);
        Assert.Equal("Fabrikam", project.CustomerName);
        Assert.Equal([1, 2, 3], project.CompanyPortalLogoPng);
        var msi = Assert.Single(project.Components.OfType<MsiComponent>());
        Assert.Equal("installer", File.ReadAllText(msi.MsiPath));
        Assert.Equal("transform", File.ReadAllText(msi.MstPath!));
        Assert.StartsWith(moved, msi.MsiPath);
        Assert.Equal("settings", File.ReadAllText(Path.Combine(project.Apps[0].SourceFolder!, "data", "deep", "config.ini")));
        var script = Assert.Single(project.Components.OfType<PowerShellScriptComponent>());
        Assert.Equal("Write-Output 'profile'", script.InstallCode);
        Assert.Equal("profile.ps1", script.InstallFileName);
        // The tenant links stay, the build of the original does not come along.
        Assert.Equal("app-1", project.Apps[0].IntuneAppIds["North"]);
        Assert.Single(project.Apps[0].Assignments["North"]);
        Assert.Null(project.Apps[0].LastIntuneWin);
        Assert.Null(project.Apps[0].LastBuildUtc);
    }

    [Fact]
    public void One_entry_per_package_and_organization()
    {
        LibraryPackages.Add(_library, Package(), null);
        LibraryPackages.Add(_library, Package(), "Contoso Noord");
        LibraryPackages.Add(_library, Package("Viewer"), "contoso noord");
        var same = Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package("EDITOR"), " "));
        Assert.Equal((LibraryError.AlreadyPresent, "Editor 3.2 is already in the library as a shared package."), (same.Error, same.Message));
        var other = Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package(version: "3.3"), "Contoso Noord"));
        Assert.Contains("Add this package as a new version", other.Message);
        var library = Open();
        Assert.Equal((3L, 3, 3), (library.Revision, library.PackageIds.Count, library.Versions.Count));
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(Root, "versions")).Length);
    }

    [Fact]
    public void An_incomplete_package_or_a_cancel_changes_nothing()
    {
        var file = Package();
        var before = Tree(Root);
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => LibraryPackages.Add(_library, file, null, stop.Token, new Stop(stop)));
        File.Delete(Path.Combine(_temp.FullName, "elsewhere", "settings.mst"));
        Assert.Contains("settings.mst", Assert.Throws<InvalidDataException>(() => LibraryPackages.Add(_library, file, null)).Message);
        Directory.Delete(Path.Combine(_temp.FullName, "Editor", "Editor.sources"), true);
        Assert.Contains("source folder is missing", Assert.Throws<InvalidDataException>(() => LibraryPackages.Add(_library, file, null)).Message);
        Assert.Equal(before, Tree(Root));
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "versions")));
    }

    private sealed class Stop(CancellationTokenSource source) : IProgress<string>
    {
        public void Report(string value) => source.Cancel();
    }

    [Fact]
    public void A_package_saved_again_while_it_is_added_is_refused()
    {
        var file = Package();
        var error = Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, file, null, default, new Change(file)));
        Assert.Equal(LibraryError.Busy, error.Error);
        Assert.Equal(0, Open().Revision);
    }

    private sealed class Change(string file) : IProgress<string>
    {
        public void Report(string value) { if (value.StartsWith("Checking")) File.AppendAllText(file, " "); }
    }

    [Fact]
    public void Shares_other_libraries_and_library_files_are_refused()
    {
        var file = Package();
        LibraryError Error(Action action) => Assert.Throws<LibraryStorageException>(action).Error;
        Assert.Equal(LibraryError.ReadOnly, Error(() => LibraryPackages.Add(_library with { Mode = LibraryMode.NetworkShare }, file, null)));
        Assert.Equal(LibraryError.DifferentLibrary, Error(() => LibraryPackages.Add(_library with { LibraryId = Guid.NewGuid() }, file, null)));
        var version = LibraryPackages.Add(_library, file, null);
        var inside = Path.Combine(LibraryStore.VersionFolder(Root, version.VersionId), LibraryPackages.PackageFile);
        Assert.Equal(LibraryError.InvalidFolder, Error(() => LibraryPackages.Add(_library, inside, "Other")));
        Assert.Equal(1, Open().Revision);
    }

    [Fact]
    public void Simultaneous_adds_all_arrive_and_the_same_package_only_once()
    {
        var files = Enumerable.Range(0, 6).Select(i => Package($"App {i / 2}")).ToArray();
        var refused = 0;
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 6 }, file =>
        {
            try { LibraryPackages.Add(_library, file, null); }
            catch (LibraryStorageException ex) when (ex.Error == LibraryError.AlreadyPresent) { Interlocked.Increment(ref refused); }
        });
        var library = Open();
        Assert.Equal((3L, 3, 3), (library.Revision, library.Versions.Count, refused));
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(Root, "versions")).Length);
    }

    [Fact]
    public void A_busy_library_and_an_interrupted_save_are_handled()
    {
        var file = Package();
        using (new FileStream(Path.Combine(Root, ".write.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
            Assert.Equal(LibraryError.Busy, Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, file, null)).Error);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "versions")));
        File.WriteAllText(Path.Combine(Root, "catalog-1.json"), "left behind");
        Assert.Equal(0, Open().Revision);
        LibraryPackages.Add(_library, file, null);
        Assert.Single(Open().Versions);
    }

    [Fact]
    public void A_failed_commit_leaves_the_previous_revision()
    {
        // library.json cannot be replaced by a file: the new version must disappear again.
        var file = Package();
        Directory.CreateDirectory(Path.Combine(Root, "catalog-1.json"));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, file, null));
        Assert.Equal(0, Open().Revision);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "versions")));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp"));
    }

    [Fact]
    public void Changed_files_and_paths_outside_the_version_are_not_read()
    {
        var version = LibraryPackages.Add(_library, Package(), null);
        var folder = LibraryStore.VersionFolder(Root, version.VersionId);
        var package = Path.Combine(folder, LibraryPackages.PackageFile);
        var text = File.ReadAllText(package);
        // Same length, so only the path check can refuse it.
        File.WriteAllText(package, text.Replace("sources/System x64/setup.msi", "../../../../../../setup1.msi"));
        Assert.Equal(new FileInfo(package).Length, text.Length);
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Read(Open(), version.VersionId));
        File.WriteAllText(package, text);
        LibraryPackages.Read(Open(), version.VersionId);
        File.AppendAllText(Path.Combine(folder, "sources", "System x64", "setup.msi"), "x");
        Assert.Contains("setup.msi", Assert.Throws<LibraryStorageException>(() => LibraryPackages.Read(Open(), version.VersionId)).Message);
    }

    [Fact]
    public void Old_catalogs_are_removed_but_the_recent_ones_stay()
    {
        for (var i = 0; i < 12; i++) LibraryPackages.Add(_library, Package($"App {i}"), null);
        Assert.Equal(12, Open().Revision);
        Assert.Equal(Enumerable.Range(3, 10).Select(i => $"catalog-{i}.json").Order(StringComparer.Ordinal),
            Directory.GetFiles(Root, "catalog-*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private LibraryEntry Entry(Guid id) => Open().Summaries[id];

    [Fact]
    public void New_versions_share_one_entry_and_never_replace_a_version()
    {
        var first = LibraryPackages.Add(_library, Package(), null);
        var target = LibraryPackages.Suggest(Open(), PackageProjectSerializer.Load(Package(version: "3.10")), null);
        Assert.Equal(new LibraryTarget(VersionOf: first.PackageId), target);
        var second = LibraryPackages.Add(_library, Package(version: "3.10"), null, target: target);
        var older = LibraryPackages.Add(_library, Package(version: "2.9"), null, target: target);
        Assert.All([second, older], v => Assert.Equal(first.PackageId, v.PackageId));
        Assert.Equal("3.10", Entry(first.PackageId).Version); // not 3.2, and not the one added last
        Assert.Equal(["3.10", "3.2", "2.9"], LibraryVersion.NewestFirst(Open().Versions).Select(v => v.Version));

        var before = Tree(Root);
        var error = Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package(version: "3.2"), null, target: target));
        Assert.Contains("3.2-r1", error.Message);
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package(version: "4"), "Contoso", target: target));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package(version: "4"), null, target: new(VersionOf: Guid.NewGuid())));
        Assert.Equal(before, Tree(Root));
        LibraryPackages.Add(_library, Package(version: "3.10-r1"), null, target: target);
        Assert.Equal("3.10-r1", Entry(first.PackageId).Version);
        Assert.Single(Open().PackageIds);
    }

    [Fact]
    public void A_renamed_version_keeps_its_entry_but_cannot_take_the_name_of_another()
    {
        var editor = LibraryPackages.Add(_library, Package(), null);
        LibraryPackages.Add(_library, Package("Viewer"), null);
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package("Viewer", "9"), null, target: new(VersionOf: editor.PackageId)));
        LibraryPackages.Add(_library, Package("Editor Pro", "4"), null, target: new(VersionOf: editor.PackageId));
        Assert.Equal(("Editor Pro", "4"), (Entry(editor.PackageId).Name, Entry(editor.PackageId).Version));
    }

    [Fact]
    public void A_variant_belongs_to_its_organization_and_the_shared_package()
    {
        var shared = LibraryPackages.Add(_library, Package(), null);
        var project = PackageProjectSerializer.Load(Package("Editor Zuid", "3.2-r1"));
        project.LibraryPackageId = shared.PackageId;
        var target = LibraryPackages.Suggest(Open(), project, "Zuid");
        Assert.Equal(new LibraryTarget(VariantOf: shared.PackageId), target);
        Assert.Equal(new LibraryTarget(VersionOf: shared.PackageId), LibraryPackages.Suggest(Open(), project, null));
        var variant = LibraryPackages.Add(_library, project.FilePath!, "Zuid", target: target);
        Assert.Equal(shared.PackageId, Assert.Single(Open().Variants, v => v.Key == variant.PackageId).Value);
        Assert.Equal("3.2", Entry(shared.PackageId).Version);
        // The next version from the shared package lands in the variant that is there already.
        Assert.Equal(new LibraryTarget(VersionOf: variant.PackageId), LibraryPackages.Suggest(Open(), project, "zuid"));
        project.LibraryPackageId = variant.PackageId;
        Assert.Equal(new LibraryTarget(VariantOf: shared.PackageId), LibraryPackages.Suggest(Open(), project, "Noord"));

        // The same name is linked by itself. A variant of a variant, or a shared variant, does not exist.
        var noord = LibraryPackages.Add(_library, Package(), "Noord");
        Assert.Equal(shared.PackageId, Open().Variants[noord.PackageId]);
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package("Other"), "Oost", target: new(VariantOf: variant.PackageId)));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Add(_library, Package("Other"), null, target: new(VariantOf: shared.PackageId)));
        Assert.Equal(3, Open().PackageIds.Count);
    }

    [Fact]
    public void A_shared_package_added_later_finds_its_variants()
    {
        var own = LibraryPackages.Add(_library, Package(), "Zuid");
        Assert.Empty(Open().Variants);
        var shared = LibraryPackages.Add(_library, Package(), null);
        Assert.Equal(shared.PackageId, Open().Variants[own.PackageId]);
    }

    [Fact]
    public void A_working_copy_can_change_without_touching_the_library()
    {
        var version = LibraryPackages.Add(_library, Package(), null);
        var before = Tree(Root);
        var parent = _temp.CreateSubdirectory("Work").FullName;
        var copy = PackageUpdate.Create(LibraryPackages.Read(Open(), version.VersionId, verify: true), "4.0", parent);
        var msi = Assert.Single(copy.Components.OfType<MsiComponent>());
        Assert.StartsWith(parent, msi.MsiPath);
        File.WriteAllText(msi.MsiPath, "new installer");
        PackageProjectSerializer.Save(copy, copy.FilePath!);
        Assert.Equal(before, Tree(Root));

        var loaded = PackageProjectSerializer.Load(copy.FilePath!);
        Assert.Equal(version.PackageId, loaded.LibraryPackageId);
        var added = LibraryPackages.Add(_library, copy.FilePath!, null, target: LibraryPackages.Suggest(Open(), loaded, null));
        Assert.Equal(version.PackageId, added.PackageId);
        string Installer(LibraryVersion v) => File.ReadAllText(LibraryPackages.Read(Open(), v.VersionId, verify: true).Components.OfType<MsiComponent>().Single().MsiPath);
        Assert.Equal(("installer", "new installer"), (Installer(version), Installer(added)));

        // Same size, other content: only the full check notices.
        File.WriteAllText(Path.Combine(LibraryStore.VersionFolder(Root, version.VersionId), "sources", "System x64", "setup.msi"), "INSTALLER");
        LibraryPackages.Read(Open(), version.VersionId);
        Assert.Contains("setup.msi", Assert.Throws<LibraryStorageException>(() => LibraryPackages.Read(Open(), version.VersionId, verify: true)).Message);
    }

    [Fact]
    public void A_version_or_a_whole_package_can_be_removed()
    {
        var old = LibraryPackages.Add(_library, Package(version: "3.1"), null);
        var middle = LibraryPackages.Add(_library, Package(version: "3.2"), null, target: new(VersionOf: old.PackageId));
        var newest = LibraryPackages.Add(_library, Package(version: "3.3"), null, target: new(VersionOf: old.PackageId));
        var variant = LibraryPackages.Add(_library, Package(version: "3.3-n"), "North", target: new(VariantOf: old.PackageId));
        var tenant = Guid.NewGuid();
        LibraryZones.SetTenant(_library, new(tenant, "Tenant"));
        LibraryTargets.Set(_library, new(old.PackageId, tenant, LibraryAudience.Test, null, [new() { GroupId = "g1", GroupName = "SG" }]));
        string Folder(LibraryVersion v) => LibraryStore.VersionFolder(_library.Folder, v.VersionId);

        var library = LibraryPackages.Remove(_library, old.PackageId, newest.VersionId);
        Assert.Equal("3.2", library.Summaries[old.PackageId].Version);
        Assert.Equal("Contoso", library.Summaries[old.PackageId].Publisher);
        Assert.False(Directory.Exists(Folder(newest)));
        LibraryPackages.Read(library, middle.VersionId, verify: true);
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Remove(_library, old.PackageId, newest.VersionId));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Remove(_library, old.PackageId, variant.VersionId)); // of another package
        library = LibraryPackages.Remove(_library, old.PackageId, old.VersionId);
        Assert.Equal("3.2", library.Summaries[old.PackageId].Version);
        Assert.Single(library.Targets);

        // The same version can come back: nothing of it is left.
        LibraryPackages.Add(_library, Package(version: "3.3"), null, target: new(VersionOf: old.PackageId));

        library = LibraryPackages.Remove(_library, old.PackageId);
        Assert.Equal([variant.PackageId], library.PackageIds);
        Assert.Equal(variant.VersionId, library.Versions.Single().VersionId);
        Assert.Equal((0, 0), (library.Variants.Count, library.Targets.Count));
        Assert.Single(library.Tenants);
        Assert.Equal([Folder(variant)], Directory.GetDirectories(Path.Combine(_library.Folder, "versions")));

        // The last version cannot go alone.
        library = LibraryPackages.Remove(_library, variant.PackageId, variant.VersionId);
        Assert.Equal((0, 0, 0), (library.PackageIds.Count, library.Versions.Count, library.Summaries.Count));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Remove(_library, variant.PackageId));
    }

    [Fact]
    public void Only_who_edits_the_library_can_remove_and_a_damaged_version_can_go()
    {
        var version = LibraryPackages.Add(_library, Package(), null);
        using (LibraryWriter.Acquire(_library, _temp.CreateSubdirectory("pc").FullName))
            Assert.Throws<LibraryStorageException>(() => LibraryPackages.Remove(_library, version.PackageId));
        Assert.Throws<LibraryStorageException>(() => LibraryPackages.Remove(_library with { Mode = LibraryMode.NetworkShare }, version.PackageId));
        Assert.Single(Open().Versions);
        LibraryZones.SetTenant(_library, new(Guid.NewGuid(), "Tenant"));
        Directory.Delete(LibraryStore.VersionFolder(_library.Folder, version.VersionId), recursive: true);
        Assert.Empty(LibraryPackages.Remove(_library, version.PackageId).PackageIds);
    }
}
