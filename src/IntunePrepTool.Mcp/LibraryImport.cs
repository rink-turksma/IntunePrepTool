using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;

namespace IntunePrepTool.Mcp;

/// <summary>
/// One installer → a package → the library, with one question at most when something is missing. The package stays in the package
/// folder, so a next call with the same file goes on where this one stopped.
/// </summary>
internal sealed partial class PackageActions
{
    public Func<JobList.Job, Task<JsonObject>> LibraryImport(ActionInput input, string? organization, bool shared, string? name, string? version, string? publisher, string? app, string? action)
    {
        var (location, content) = OpenLibrary();
        if (!library!.Add) throw new ActionException("This client may only search the library.", "The user can allow more under Settings, AI: skills & MCP.");
        var kind = KindOf(input.File ?? "") ?? throw new ActionException("This file type is not supported.", "Use an .msi, .exe, .msix, .appx, a bundle or a .ps1.", "file");
        var destination = Destination(content, organization, shared);
        var customer = destination is null ? null : pc.Customers.Find(destination)
            ?? throw new ActionException($"{destination} is not an organization on this PC.", "The user can add it under Settings, Organizations.", "organization");
        if (pc.Builder() is null) throw new ActionException("The .intunewin cannot be created.", Fixes["contentPrepTool"]);
        var file = Source(input.File!, customer, "file");

        // What the file says about itself. Arguments that are still missing are only asked for a new package.
        var ready = Prepare(input, customer, InstallContext.System, kind);
        if (kind == ComponentKind.PowerShellScript && string.IsNullOrWhiteSpace(version)) throw new ActionException("A script has no version of its own.", "Ask the user for the version of this package.", "version");
        var product = string.IsNullOrWhiteSpace(name) ? ready.Name.Trim() : name.Trim();
        var number = string.IsNullOrWhiteSpace(version) ? ready.Version.Trim() : version.Trim();
        if (product.Length == 0) throw new ActionException("The file has no product name.", "Ask the user for a package name.", "name");
        if (number.Length == 0) throw new ActionException("The file has no version.", "Ask the user for the version.", "version");

        var own = content.Summaries.Values.Where(e => AiLibrary.Same(e.Organization, destination)).ToArray();
        var entry = own.FirstOrDefault(e => AiLibrary.Same(e.Name, product));
        if (entry is null && string.IsNullOrWhiteSpace(name) && Bare(product) is { Length: > 0 } bare && own.Where(e => Bare(e.Name) == bare).ToArray() is { Length: > 0 } alike)
            throw new ActionException($"This looks like a new version of {string.Join(" or ", alike.Take(3).Select(e => e.Name))}. The file calls itself {product}.",
                "Ask the user. Give name: that exact library name for a new version, or another name for a new package.", "name");
        var versions = LibraryVersion.NewestFirst(content.Versions.Where(v => entry != null && v.PackageId == entry.PackageId)).ToArray();
        var same = versions.FirstOrDefault(v => AiLibrary.Same(v.Version, number));

        return job => Task.Run(async () =>
        {
            var ct = job.Stop.Token;
            job.Stage = "comparing with the library";
            var hash = Hash(file, ct);
            if (same is not null)
            {
                // A repeated call, or a file that somebody else added already.
                if (Holds(content, same.VersionId, hash, file, kind))
                    return new JsonObject { ["state"] = "done", ["added"] = false, ["result"] = "already in the library", ["name"] = entry!.Name, ["version"] = same.Version, ["next"] = "Nothing to do: this installer is in that version." };
                throw new ActionException($"The library has {entry!.Name} {same.Version} already, with another installer or script.", $"A version never changes. Ask the user whether this one gets its own version, such as {number}-r1, and give version.", "version");
            }

            job.Stage = "making the package";
            var notes = new JsonArray();
            void Note(JsonObject made)
            {
                foreach (var note in made["notes"]?.AsArray() ?? []) notes.Add(note!.DeepClone());
            }
            var full = $"{entry?.Name ?? product} {number}";
            var path = PackageFolder.Find(Root, $"{full}/{full}{PackageProject.FileExtension}", PackageProject.FileExtension) is { } earlier ? Relative(earlier.FullName) : null;
            if (path is not null)
            {
                // Made before, by an import that had to wait for an answer or by the user.
                var (known, _) = Load(path);
                // A package for one customer never changes sides, unless the library itself has it like that.
                var other = known.CustomerName is { Length: > 0 } made && (destination is not null ? !AiLibrary.Same(made, destination) : known.LibraryPackageId is null);
                if (other || !Uses(known, hash, file, kind, ct))
                    throw new ActionException($"The package folder has another package {full}.", "Ask the user. ipt_library_add adds that one as it is; another version or name makes a new one.", "name", "version");
            }
            else if (versions.Length > 0)
            {
                var original = LibraryPackages.Read(content, versions[0].VersionId, verify: true, ct);
                var made = UpdateFrom(original, Root, number, input, action);
                Note(made);
                notes.Add($"Based on version {versions[0].Version} from the library, with its actions and settings.");
                path = made["path"]!.ToString();
            }
            else
            {
                var made = Create(input, customer?.Name ?? "none", app, product, number, publisher);
                Note(made);
                path = made["path"]!.ToString();
            }

            var (project, _) = Load(path);
            if (Open(project) is not null && !string.IsNullOrWhiteSpace(input.Uninstall))
            {
                await ExeUninstall(path, null, input.Uninstall)(job).ConfigureAwait(false);
                (project, _) = Load(path);
            }
            if (Open(project) is not null)
            {
                var waiting = new JsonObject
                {
                    ["state"] = "done", ["added"] = false, ["path"] = path, ["needs"] = new JsonArray("uninstall"),
                    ["next"] = "Not in the library yet: it is not known how this EXE is uninstalled. Run ipt_exe_uninstall for this path (it uses Windows Sandbox), or ask the user for a silent uninstall command. Then call ipt_library_import again with the same file."
                };
                if (notes.Count > 0) waiting["notes"] = notes;
                return waiting;
            }
            // Built in the package folder first: the same .intunewin can then be tested with ipt_test and is the one in the library.
            if (!LibraryPackages.HasCurrentBuilds(project, ct)) await Build(path, null)(job).ConfigureAwait(false);
            var answer = await LibraryAdd(path, destination, destination is null)(job).ConfigureAwait(false);
            answer["added"] = true;
            answer["path"] = path;
            if (versions.Length > 0) answer["previous"] = versions[0].Version;
            if (notes.Count > 0) answer["notes"] = notes;
            answer["next"] = "Not tested yet: ipt_test can test this path, which has the same .intunewin. Nothing changed in Intune.";
            return answer;
        });
    }

    /// <summary>The name without version numbers and architecture: "7-Zip 24.08 (x64 edition)" and "7-Zip 25.01 (x64 edition)" are the same product.</summary>
    internal static string Bare(string name)
    {
        name = Regex.Replace(name.ToUpperInvariant(), @"\b(X64|X86|AMD64|ARM64|(32|64)[- ]?BIT|EDITION|VERSION)\b|\bV?\d+(\.\d+)+\b|\b(19|20)\d\d\b", " ", RegexOptions.CultureInvariant);
        return Regex.Replace(name, @"[^\p{L}\p{Nd}+#]+", " ").Trim();
    }

    private static string Hash(string file, CancellationToken token) => BlockingIo.Run(() =>
    {
        using var stream = File.OpenRead(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        for (int count; (count = stream.Read(buffer)) > 0;)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }, token);

    /// <summary>A script is kept in the package itself, an installer as a file.</summary>
    private static bool Holds(LibrarySnapshot content, Guid versionId, string hash, string file, ComponentKind kind) => kind == ComponentKind.PowerShellScript
        ? HasScript(LibraryPackages.Read(content, versionId), file) : LibraryPackages.HasFile(content, versionId, hash);

    private static bool Uses(PackageProject project, string hash, string file, ComponentKind kind, CancellationToken token) => kind == ComponentKind.PowerShellScript ? HasScript(project, file)
        : project.Components.Select(c => c switch { MsiComponent m => m.MsiPath, ExeComponent e => e.ExePath, MsixComponent x => x.PackagePath, _ => null })
            .Any(f => !string.IsNullOrWhiteSpace(f) && File.Exists(f) && Hash(f, token) == hash);

    private static bool HasScript(PackageProject project, string file)
    {
        static string Lines(string? code) => (code ?? "").ReplaceLineEndings("\n").Trim();
        var code = Lines(Script(file, "file"));
        return project.Components.OfType<PowerShellScriptComponent>().Any(s => Lines(s.GetCode(false)) == code);
    }
}
