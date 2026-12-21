using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Persistence;

namespace IntunePrepTool.App.Shell;

/// <summary>
/// Saves a draft of the open package every few seconds while it has unsaved changes, and offers the drafts of
/// sessions that ended without saving. The package file itself is never touched.
/// </summary>
internal sealed class DraftKeeper : IDisposable
{
    private readonly AppSession _session;
    private readonly DraftStore _store;
    private readonly Action<string> _status;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 5000 };
    private PackageProject? _project;
    private DateTime? _saved;
    private bool _warned;

    public DraftKeeper(AppSession session, DraftStore store, Action<string> status)
    {
        _session = session;
        _store = store;
        _status = status;
        _timer.Tick += (_, _) => SaveNow();
        _session.ProjectChanged += OnProjectChanged;
        _timer.Start();
    }

    private void OnProjectChanged(object? sender, EventArgs e)
    {
        var replaced = !ReferenceEquals(_project, _session.Project);
        _project = _session.Project;
        // Saved, closed or another package: the draft is no longer needed.
        if (replaced || _project is not { IsDirty: true }) Clear();
    }

    public void SaveNow()
    {
        if (_session.Project is not { IsDirty: true } project || _saved == project.ModifiedUtc) return;
        try
        {
            var modified = project.ModifiedUtc;
            _store.Save(project);
            _saved = modified;
            _warned = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_warned) _status($"Unsaved changes cannot be kept for recovery. {ex.Message}");
            _warned = true;
        }
    }

    public void Clear()
    {
        if (_saved is null) return;
        try
        {
            _store.Clear();
            _saved = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Offered once more at the next start; the user can delete it there.
        }
    }

    /// <summary>Asks per draft what to do. Returns the package to open, or null.</summary>
    public PackageProject? OfferRecovery(IWin32Window owner)
    {
        IReadOnlyList<PackageDraft> drafts;
        try { drafts = _store.Recoverable(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        for (var i = 0; i < drafts.Count; i++)
        {
            var draft = drafts[i];
            var restore = new TaskDialogButton("Recover");
            var delete = new TaskDialogButton("Delete draft");
            var later = new TaskDialogButton("Ask again later");
            var page = new TaskDialogPage
            {
                Caption = "Recover unsaved work",
                Heading = $"{draft.Name} was not saved",
                Text = $"IntunePrepTool closed while this package had unsaved changes. Last draft: {draft.SavedUtc.ToLocalTime():g}.\n\n" +
                       (draft.OriginalPath is null ? "The package was never saved to a file." : $"File: {draft.OriginalPath}") +
                       (drafts.Count - i > 1 ? $"\n\n{drafts.Count - i - 1} more draft(s) after this one." : string.Empty),
                Icon = TaskDialogIcon.Information,
                Buttons = { restore, delete, later },
                DefaultButton = restore
            };
            var answer = TaskDialog.ShowDialog(owner, page);
            try
            {
                if (answer == restore)
                {
                    var project = DraftStore.Restore(draft);
                    // Write the draft of this session before the old one goes.
                    _session.SetProject(project);
                    SaveNow();
                    if (_saved is not null) DraftStore.Delete(draft);
                    _status(draft.OriginalPath is not null && project.FilePath is null
                        ? $"Recovered {project.FullName}. The original file changed or is missing, so saving asks for a new file."
                        : $"Recovered {project.FullName}. Review and save the package.");
                    return project;
                }
                if (answer != delete) return null;
                DraftStore.Delete(draft);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                MessageBox.Show(owner, ex.Message, "Recover unsaved work", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        return null;
    }

    public void Dispose()
    {
        _session.ProjectChanged -= OnProjectChanged;
        _timer.Dispose();
        _store.Dispose();
    }
}
