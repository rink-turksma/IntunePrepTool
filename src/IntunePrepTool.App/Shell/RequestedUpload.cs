using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IntunePrepTool.App.Views;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;
using IntunePrepTool.Core.Upload;

namespace IntunePrepTool.App.Shell;

/// <summary>
/// The upload window for a request of an AI client. The request only fills in the window. The user approves by choosing
/// Upload; there is no other way to start it.
/// </summary>
internal static class RequestedUpload
{
    public static void Run(AppServices services, string file)
    {
        var request = JsonSerializer.Deserialize<ApprovalRequest>(File.ReadAllText(file)) ?? throw new InvalidDataException("The upload request is empty.");
        var outcome = Open(services, request, Application.Run);
        try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, ApprovalRequest.ResultFile), JsonSerializer.Serialize(outcome)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the client stopped waiting
    }

    /// <summary>The window for changed assignments, in the same way.</summary>
    public static void RunAssignments(AppServices services, string file)
    {
        var request = JsonSerializer.Deserialize<AssignmentRequest>(File.ReadAllText(file)) ?? throw new InvalidDataException("The request is empty.");
        var outcome = OpenAssignments(services, request, Application.Run);
        try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, ApprovalRequest.ResultFile), JsonSerializer.Serialize(outcome)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the client stopped waiting
    }

    internal static AssignmentOutcome OpenAssignments(AppServices services, AssignmentRequest request, Action<ProposedAssignmentsForm> show)
    {
        using var single = new Mutex(false, "IntunePrepTool-assign-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.AppId.ToUpperInvariant()))));
        try { if (!single.WaitOne(0)) return new(AssignmentOutcome.AlreadyOpen); }
        catch (AbandonedMutexException) { }
        try
        {
            using var form = new ProposedAssignmentsForm(services, request);
            show(form);
            return form.Outcome;
        }
        finally { single.ReleaseMutex(); }
    }

    internal static ApprovalOutcome Open(AppServices services, ApprovalRequest request, Action<Form> show)
    {
        // Two windows for one package could upload it twice.
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(request.Package).ToUpperInvariant())));
        using var single = new Mutex(false, "IntunePrepTool-upload-" + name);
        try { if (!single.WaitOne(0)) return new(ApprovalOutcome.AlreadyOpen); }
        catch (AbandonedMutexException) { }
        try
        {
            PackageProject project;
            try
            {
                if (Digest(request.Package) != request.Digest) return new(ApprovalOutcome.Changed);
                project = PackageProjectSerializer.Load(request.Package);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
            {
                return new(ApprovalOutcome.Changed);
            }
            using var form = new UploadForm(services, project, request.Tenant, request: request);
            show(form);
            if (form.Uploaded || form.Changed) Save(project, request, form);
            return ApprovalOutcome.From(form.Results, request.Apps);
        }
        finally { single.ReleaseMutex(); }
    }

    private static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    /// <summary>Only what the upload changed goes into the file: the editor can have saved the package in the meantime.</summary>
    private static void Save(PackageProject uploaded, ApprovalRequest request, UploadForm form)
    {
        try
        {
            var project = PackageProjectSerializer.Load(request.Package);
            foreach (var key in request.Apps)
            {
                var from = uploaded.Apps.FirstOrDefault(a => a.Key == key);
                var to = project.Apps.FirstOrDefault(a => a.Key == key);
                if (from is null || to is null) continue;
                if (form.Results.Any(r => r.Target.Key == key))
                {
                    to.IntuneAppIds[request.Tenant] = from.IntuneAppIds[request.Tenant];
                    to.LastUploadUtc = from.LastUploadUtc;
                    to.LastUploadTenant = from.LastUploadTenant;
                }
                if (!form.Changed) continue;
                if (from.Assignments.TryGetValue(request.Tenant, out var assignments)) to.Assignments[request.Tenant] = assignments;
                else to.Assignments.Remove(request.Tenant);
            }
            PackageProjectSerializer.Save(project, request.Package);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            MessageBox.Show("The package file could not be saved, so it does not know this upload yet." + Environment.NewLine +
                string.Join(Environment.NewLine, form.Results.Select(r => $"{r.DisplayName}: {r.AppId}")) + Environment.NewLine + Environment.NewLine + ex.Message,
                "Upload to Intune", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
