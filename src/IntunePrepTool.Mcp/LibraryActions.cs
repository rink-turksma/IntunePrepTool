using System.Text.Json.Nodes;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Core.Building;
using IntunePrepTool.Core.Library;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Mcp;

/// <summary>
/// The Package Library for an AI client: search, status and adding one package. Only the library, organization and access that the
/// user chose for this client. Groups, zones, rollouts and taking over an editing session are not here: those are for the user.
/// </summary>
internal sealed partial class PackageActions
{
    private const int PageSize = 20, MaxTenants = 20, MaxVersions = 10;
    private static readonly TimeSpan LibraryWait = TimeSpan.FromSeconds(15);

    /// <summary>Own texts: messages of the library can name colleagues and computers.</summary>
    private static ActionException OfLibrary(LibraryStorageException problem) => problem.Error switch
    {
        LibraryError.AlreadyPresent => new(problem.Message, "Nothing was added. Make a new version with ipt_update if this package is different."),
        LibraryError.Busy => new("Someone is editing or saving this library now.", "Nothing was added. Tell the user, and try again later. The user can see in the Package Library who it is."),
        LibraryError.NotWriter or LibraryError.ReadOnly => new("The editing session of the library ended.", "Nothing was added. The user can look in the Package Library."),
        LibraryError.InvalidData => new("The library or this version could not be read correctly.", "Ask the user to open the Package Library."),
        _ => new("The library is not available.", "Ask the user to open the Package Library and check the folder or connection.")
    };

    private (LibraryLocation Location, LibrarySnapshot Library) OpenLibrary()
    {
        if (library is null) throw new ActionException("This client has no access to a library.", "The user can allow it under Settings, AI: skills & MCP.");
        if (pc.Library() is not { } location || location.LibraryId != library.LibraryId)
            throw new ActionException("IntunePrepTool now uses another library than the one this client may use.", "Ask the user to choose it again under Settings, AI: skills & MCP.");
        using var wait = new CancellationTokenSource(LibraryWait);
        try { return (location, BlockingIo.Run(() => LibraryStore.Open(location.Folder, location.LibraryId, location.Mode), wait.Token)); }
        catch (OperationCanceledException) { throw new ActionException("The library did not answer.", "Ask the user to check the network connection."); }
    }

    private static JsonObject Entry(LibraryEntry entry)
    {
        var item = new JsonObject { ["name"] = entry.Name, ["version"] = entry.Version };
        if (entry.Publisher is { Length: > 0 }) item["publisher"] = entry.Publisher;
        if (entry.Organization is { Length: > 0 }) item["organization"] = entry.Organization;
        return item;
    }

    public JsonObject LibraryList(string? query, int page)
    {
        var (_, content) = OpenLibrary();
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var found = content.Summaries.Values.Where(e => library!.Sees(e.Organization) &&
                words.All(w => new[] { e.Name, e.Version, e.Publisher, e.Organization }.Any(v => v?.Contains(w, StringComparison.CurrentCultureIgnoreCase) == true)))
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Organization, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var skip = (long)(page - 1) * PageSize;
        var answer = new JsonObject
        {
            ["schema"] = 1, ["scope"] = library!.ScopeText, ["total"] = found.Length,
            ["packages"] = new JsonArray([.. (skip >= found.Length ? [] : found.Skip((int)skip).Take(PageSize)).Select(e => (JsonNode)Entry(e))])
        };
        if (skip + PageSize < found.Length) answer["nextPage"] = page + 1;
        return answer;
    }

    /// <summary>A package and its variants have the same name, so there can be more than one.</summary>
    public JsonObject LibraryStatusOf(string name, string? organization)
    {
        var (_, content) = OpenLibrary();
        var found = content.Summaries.Values.Where(e => library!.Sees(e.Organization) && AiLibrary.Same(e.Name, name) &&
            (string.IsNullOrWhiteSpace(organization) || AiLibrary.Same(e.Organization, organization))).OrderBy(e => e.Organization, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (found.Length == 0) throw new ActionException("This package is not in the library, or this client may not see it.", "Search with ipt_library_list and give the exact name.", "name");
        return new JsonObject { ["schema"] = 1, ["packages"] = new JsonArray([.. found.Take(5).Select(e => (JsonNode)Status(content, e))]), ["truncated"] = found.Length > 5 };
    }

    private JsonObject Status(LibrarySnapshot content, LibraryEntry entry)
    {
        var versions = LibraryVersion.NewestFirst(content.Versions.Where(v => v.PackageId == entry.PackageId)).ToArray();
        var item = Entry(entry);
        item["versions"] = new JsonArray([.. versions.Take(MaxVersions).Select(v => (JsonNode)new JsonObject { ["version"] = v.Version, ["added"] = v.AddedUtc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) })]);
        if (versions.Length > MaxVersions) item["olderVersions"] = versions.Length - MaxVersions;
        if (versions.Length == 0) return item;

        var zones = content.Zones.ToDictionary(z => z.ZoneId, z => z.Name);
        // The name of a tenant can tell who the customer is.
        var all = LibraryTargets.Tenants(content, entry.PackageId);
        var tenants = all.Where(t => library!.Sees(t.Tenant.Organization)).ToArray();
        var lines = LibraryStatus.Overview(content, entry.PackageId, LibraryPackages.AppList(content, versions[0].VersionId)).ToLookup(l => (l.Tenant.Tenant.TenantId, l.Tenant.ZoneId));
        item["tenants"] = new JsonArray([.. tenants.Take(MaxTenants).Select(t =>
        {
            var row = new JsonObject { ["tenant"] = t.Tenant.Name };
            if (t.ZoneId is { } zone) row["zone"] = zones.GetValueOrDefault(zone);
            if (t.OwnVariant is not null) row["usesOwnVariant"] = true;
            else row["apps"] = new JsonArray([.. lines[(t.Tenant.TenantId, t.ZoneId)].Select(l => (JsonNode)new JsonObject
            {
                ["app"] = l.AppKey, ["test"] = l.Test.Text, ["production"] = l.Production.Text,
                ["read"] = l.ReadUtc?.ToString("yyyy-MM-dd HH:mm'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? "never"
            })]);
            return (JsonNode)row;
        })]);
        // A tenant is there once for each of its zones.
        var hidden = all.Select(t => t.Tenant.TenantId).Distinct().Count() - tenants.Take(MaxTenants).Select(t => t.Tenant.TenantId).Distinct().Count();
        if (hidden > 0) item["tenantsNotShown"] = hidden;
        return item;
    }

    /// <summary>Where the package goes is a choice of the user: either fixed for this client, or given with the call.</summary>
    private string? Destination(LibrarySnapshot content, string? organization, bool shared)
    {
        organization = string.IsNullOrWhiteSpace(organization) ? null : organization.Trim();
        if (organization != null && shared) throw new ActionException("Give either organization or shared.", null, "organization", "shared");
        if (!library!.Everything)
        {
            if (organization is null ? shared && library.Organization != null : !AiLibrary.Same(organization, library.Organization))
                throw new ActionException($"This client may only add {(library.Organization is { } own ? $"packages of {own}" : "shared packages")}.", "The user can change that under Settings, AI: skills & MCP.", "organization", "shared");
            return library.Organization;
        }
        if (shared) return null;
        if (organization is null)
            throw new ActionException("It is not known for whom this package is.", "Ask the user once: for everyone (shared) or for one organization?", "organization", "shared");
        return pc.Customers.Find(organization)?.Name ?? content.Summaries.Values.FirstOrDefault(e => AiLibrary.Same(e.Organization, organization))?.Organization
            ?? throw new ActionException("This organization is not known.", "Ask the user for the exact name. Organizations are managed in IntunePrepTool.", "organization");
    }

    private void CheckForLibrary(PackageProject project)
    {
        // The same rules as for a build: only files that this client may use are copied to where others can read them.
        if (Issues(project).FirstOrDefault(i => i.Field is not ("windowsSandbox" or "contentPrepTool")) is { Field: not null } issue)
            throw new ActionException($"{issue.At}: {Fixes[issue.Field]}", "Run ipt_validate for all issues.");
    }

    public Func<JobList.Job, Task<JsonObject>> LibraryAdd(string path, string? organization, bool shared)
    {
        var (project, _) = Load(path);
        var (location, content) = OpenLibrary();
        if (!library!.Add) throw new ActionException("This client may only search the library.", "The user can allow more under Settings, AI: skills & MCP.");
        var destination = Destination(content, organization, shared);
        if (project.CustomerName is { Length: > 0 } customer && !AiLibrary.Same(customer, destination))
        {
            if (destination is not null) throw new ActionException($"This package was made for {customer}, not for {destination}.", "Ask the user. The organization of a package can be changed in IntunePrepTool.", "organization");
            if (!shared) throw new ActionException($"This package was made for {customer}.", "Ask the user whether everyone may see it, and only then give shared true.", "shared");
        }
        CheckForLibrary(project);
        var tool = new LibraryBuildTool(pc.Builder(), pc.Customers) { Template = pc.DocumentTemplate() };
        if (tool.Builder is null && !LibraryPackages.HasCurrentBuilds(project)) throw new ActionException("The .intunewin of this package cannot be created.", Fixes["contentPrepTool"]);
        return job => Task.Run(() =>
        {
            job.Stage = "opening the library";
            // One writer at a time, for all windows, clients and PCs. This never takes over from someone else.
            using var writer = pc.Edit(location);
            using var alive = new System.Threading.Timer(_ => writer.Beat(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            job.Stage = "copying the files, and creating the .intunewin when there is no current one";
            var before = LibraryStore.Open(location.Folder, location.LibraryId, location.Mode);
            var target = LibraryPackages.Suggest(before, project, destination);
            var added = LibraryPackages.Add(location, project.FilePath!, destination, job.Stop.Token, null, target, writer, CheckForLibrary, tool);
            var answer = new JsonObject
            {
                ["state"] = "done", ["result"] = target?.VersionOf is not null ? "new version" : target?.VariantOf is not null ? "new variant of a shared package" : "new package",
                ["name"] = project.Name, ["version"] = added.Version, ["contains"] = "sources, .intunewin and detection script of each app, and the documentation"
            };
            if (!tool.Notes.IsEmpty) answer["notes"] = new JsonArray([.. tool.Notes.Select(n => (JsonNode)n)]);
            answer[destination is null ? "shared" : "organization"] = destination is null ? true : destination;
            answer["next"] = "Nothing changed in Intune. The user gives it to tenants with Promote in the Package Library.";
            return answer;
        });
    }
}
