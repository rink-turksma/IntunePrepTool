using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.Core.Upload;

/// <summary>
/// An upload that an AI client asks for. It approves nothing: IntunePrepTool shows it in its upload window, and only the
/// user can start the upload there. <paramref name="Digest"/> is the SHA-256 of the package file that the request is about.
/// </summary>
public sealed record ApprovalRequest(string Package, string Digest, string Tenant, IReadOnlyList<string> Apps, bool Update)
{
    /// <summary>Starts IntunePrepTool.exe with a request file.</summary>
    public const string Option = "--upload-request";

    public const string ResultFile = "result.json";
}

/// <summary>What the user did with the request, and what is in Intune now.</summary>
public sealed record ApprovalOutcome(string State, IReadOnlyList<ApprovalOutcome.App>? Apps = null)
{
    public sealed record App(string Key, string Id, bool Updated, bool? Relationships, bool? Assignments);

    /// <summary>All requested apps are in Intune and every step is confirmed.</summary>
    public const string Uploaded = "uploaded";

    /// <summary>Something is in Intune, but an app or a step is missing.</summary>
    public const string Incomplete = "incomplete";

    /// <summary>The window was closed and nothing was uploaded.</summary>
    public const string NotUploaded = "notUploaded";

    /// <summary>The package file is not the one of the request any more.</summary>
    public const string Changed = "packageChanged";

    /// <summary>There is already an upload window for this package.</summary>
    public const string AlreadyOpen = "alreadyOpen";

    public static ApprovalOutcome From(IReadOnlyCollection<UploadedApp> results, IReadOnlyCollection<string> requested) => new(
        results.Count == 0 ? NotUploaded
        : requested.All(k => results.Any(r => r.Target.Key == k)) && results.All(r => r.Relationships?.Success != false && r.Assignments?.Success != false) ? Uploaded : Incomplete,
        [.. results.Select(r => new App(r.Target.Key, r.AppId, r.Updated, r.Relationships?.Success, r.Assignments?.Success))]);
}
