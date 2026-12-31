namespace IntunePrepTool.Core.Ai;

/// <summary>
/// What the user allows one client in one Package Library. Never a folder: the server uses the library that is chosen in
/// IntunePrepTool, and only when it has this ID.
/// </summary>
/// <param name="Add">Also add packages. Needs <see cref="AiAccess.Build"/>.</param>
/// <param name="Organization">Null: only shared packages, unless <paramref name="Everything"/>.</param>
/// <param name="Everything">The packages of all organizations.</param>
public sealed record AiLibrary(Guid LibraryId, bool Add = false, string? Organization = null, bool Everything = false)
{
    public const string Option = "--library";
    private const string Read = "read", Write = "add", Shared = "shared", All = "all", Prefix = "organization=";

    public bool Sees(string? organization) => Everything || string.IsNullOrWhiteSpace(organization) || Same(organization, Organization);

    public string ScopeText => Everything ? "all organizations" : Organization is { } name ? $"shared packages and {name}" : "shared packages";

    internal static bool Same(string? a, string? b) => (a ?? "").Trim().Equals((b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<string> Options => [Option, LibraryId.ToString("D"), Add ? Write : Read, Everything ? All : Organization is { } name ? Prefix + name : Shared];

    /// <summary>Exactly what <see cref="Options"/> makes. Anything else is refused as a whole.</summary>
    public static bool TryParse(IReadOnlyList<string> options, out AiLibrary? library)
    {
        library = null;
        if (options is not [Option, var id, Read or Write, var scope] || !Guid.TryParseExact(id, "D", out var value) || value == Guid.Empty) return false;
        var organization = scope.StartsWith(Prefix, StringComparison.Ordinal) ? scope[Prefix.Length..].Trim() : null;
        if (organization is null ? scope is not (Shared or All) : organization.Length == 0) return false;
        library = new(value, options[2] == Write, organization, scope == All);
        return true;
    }

    /// <summary>The part of a whole command line. Null when it is not there.</summary>
    internal static AiLibrary? Find(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
            if (arguments[i] == Option) return TryParse([.. arguments.Skip(i)], out var library) ? library : null;
        return null;
    }
}
