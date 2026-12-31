namespace IntunePrepTool.Core.Library;

/// <summary>
/// Zones and the tenants in them. Every method saves one change as a new revision and returns it. Nothing here touches Intune:
/// a zone only decides which tenants a next proposal is for.
/// </summary>
public static class LibraryZones
{
    public const int MaximumName = 60;

    public static LibrarySnapshot Add(LibraryLocation library, string name, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
        draft.Zones.Add(new(Guid.NewGuid(), Name(draft.Zones, name, null))));

    public static LibrarySnapshot Rename(LibraryLocation library, Guid zoneId, string name, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        var zones = draft.Zones;
        var index = Find(zones, zoneId);
        zones[index] = zones[index] with { Name = Name(zones, name, zoneId) };
    });

    /// <param name="direction">Negative = up. At the first or last place nothing changes.</param>
    public static LibrarySnapshot Move(LibraryLocation library, Guid zoneId, int direction, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        var zones = draft.Zones;
        var index = Find(zones, zoneId);
        var other = index + Math.Sign(direction);
        if (other >= 0 && other < zones.Count) (zones[index], zones[other]) = (zones[other], zones[index]);
    });

    public static LibrarySnapshot Delete(LibraryLocation library, Guid zoneId, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        var (zones, tenants) = (draft.Zones, draft.Tenants);
        var index = Find(zones, zoneId);
        if (tenants.Count(t => t.ZoneId == zoneId) is > 0 and var count)
            throw new LibraryStorageException(LibraryError.InvalidData, $"{zones[index].Name} still has {count} {(count == 1 ? "tenant" : "tenants")}. Choose another zone for {(count == 1 ? "it" : "them")} first.");
        zones.RemoveAt(index);
    });

    /// <summary>Adds the tenant, or replaces its name, organization and zone.</summary>
    public static LibrarySnapshot SetTenant(LibraryLocation library, LibraryTenant tenant, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        var (zones, tenants) = (draft.Zones, draft.Tenants);
        if (tenant.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(tenant.Name)) throw new ArgumentException("A tenant needs an ID and a name.", nameof(tenant));
        if (tenant.ZoneId is { } zone) Find(zones, zone);
        var value = tenant with { Name = tenant.Name.Trim(), Organization = string.IsNullOrWhiteSpace(tenant.Organization) ? null : tenant.Organization.Trim() };
        var index = tenants.FindIndex(t => t.TenantId == tenant.TenantId);
        if (index < 0) tenants.Add(value);
        else tenants[index] = value;
    });

    /// <summary>The library forgets the tenant, the groups that were chosen for it and what was read from it. The tenant itself and its settings on any PC stay.</summary>
    public static LibrarySnapshot RemoveTenant(LibraryLocation library, Guid tenantId, LibraryWriter? writer = null) => LibraryStore.Change(library, writer, draft =>
    {
        draft.Targets.RemoveAll(t => t.TenantId == tenantId);
        draft.Apps.RemoveAll(a => a.TenantId == tenantId);
        draft.Tenants.RemoveAll(t => t.TenantId == tenantId);
    });

    private static int Find(List<LibraryZone> zones, Guid zoneId) => zones.FindIndex(z => z.ZoneId == zoneId) is >= 0 and var index ? index
        : throw new LibraryStorageException(LibraryError.InvalidData, "This zone is no longer in the library. Refresh and try again.");

    private static string Name(List<LibraryZone> zones, string name, Guid? self)
    {
        name = name.Trim();
        if (name.Length is 0 or > MaximumName || name.Any(char.IsControl))
            throw new LibraryStorageException(LibraryError.InvalidData, $"Enter a zone name of at most {MaximumName} characters.");
        if (zones.Any(z => z.ZoneId != self && LibraryStore.Same(z.Name, name)))
            throw new LibraryStorageException(LibraryError.AlreadyPresent, $"There is already a zone named {name}.");
        return name;
    }
}
