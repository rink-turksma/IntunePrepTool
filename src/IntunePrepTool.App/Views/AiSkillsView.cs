using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

internal sealed class AiSkillsView : AppView
{
    private readonly AiProfileManager _manager;
    private readonly string _home;
    private readonly string _server;
    private readonly AiServerCopy _copy;
    private readonly Func<AiClient, AiClientLocation> _locate;
    private readonly Func<string?, string?> _choose;
    private readonly Func<AiLibrarySource> _libraries;
    private readonly List<AiClientCard> _cards = [];
    private readonly OtherAiCard _other;
    private readonly CancellationTokenSource _stop = new();
    private ModernButton? _refresh;
    private readonly Label _note = Ui.Secondary("");
    private readonly AiPromptCard _prompts;
    private readonly ScrollStack _list = new();
    private bool _busy;

    public override string Title => "AI: skills & MCP";
    public override string Subtitle => "Connect a local AI client to IntunePrepTool. Each client gets its own package folder.";
    public override string NavKey => "ai-skills";
    public override IEnumerable<Control> CreateHeaderActions()
    {
        _refresh = new ModernButton("Refresh", ButtonVariant.Secondary, Icons.Refresh) { Enabled = !_busy };
        _refresh.Click += async (_, _) => await ReloadAsync();
        return [_refresh];
    }

    public AiSkillsView() : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.ProcessPath ?? "") { }

    internal AiSkillsView(string home, string server, Func<AiClient, AiClientLocation>? locate = null,
        Func<string?, string?>? choose = null, Func<AiLibrarySource>? libraries = null)
    {
        _libraries = libraries ?? AiLibrarySource.ForThisPc;
        _home = home;
        _manager = new AiProfileManager(home);
        _prompts = new AiPromptCard(_list);
        _server = server;
        _copy = new AiServerCopy(home, server);
        _locate = locate ?? (client => AiClientLocation.Find(client, home));
        _choose = choose ?? ChooseFolder;
        Controls.Add(_list);

        var intro = _list.Add(new StackCard { Padding = new Padding(S(18), S(12), S(18), S(12)) });
        var mode = Ui.Row(S(5));
        mode.Controls.Add(new Pill("Simple mode", Icons.Check));
        mode.Controls.Add(Ui.Text("Read-only, unless you allow more per client", Theme.BodyStrong).With(l => l.Margin = new Padding(S(4), S(3), 0, 0)));
        intro.Add(mode, false);
        intro.Add(Ui.Secondary("Clients can request summaries of .iptpkg files in the chosen folder and its subfolders. " +
            "Summaries include customer and package names. Scripts, arguments and registry values stay private. " +
            "Create, build and test adds Word documentation, new packages and versions, .intunewin builds and Windows Sandbox tests. " +
            "Existing packages are not overwritten and nothing is installed on this PC. With Also ask for uploads, a client can open the upload window with a tested build, or a window with changed assignments. " +
            "Only you can upload or save there. Access to the Package Library is a separate choice per client. An AI tool can never roll out from the library."));
        intro.Add(_note);
        foreach (var client in new[] { AiClient.ClaudeDesktop, AiClient.ClaudeCode, AiClient.Codex, AiClient.CopilotCli })
        {
            var card = _list.Add(new AiClientCard(client));
            _cards.Add(card);
            card.Folder.Click += (_, _) => Pick(card);
            card.Connect.Click += async (_, _) => await ApplyAsync(card, false);
            card.ConfirmRemove.Click += async (_, _) => await ApplyAsync(card, true);
            card.Prepare.Click += async (_, _) => await PrepareAsync(card);
            card.Test.Click += async (_, _) => await ProbeAsync(card);
            card.Prompts.Click += (_, _) =>
            {
                _prompts.SelectClient(card.Client);
                _list.ScrollControlIntoView(_prompts);
                _prompts.TaskChoice.Focus();
            };
            card.SaveSkill.Click += (_, _) => SaveSkill(card.Message);
        }

        _other = _list.Add(new OtherAiCard(home, _copy, () => AiServerProbe.Available(_server), current => _choose(current), SaveSkill));

        _list.Add(_prompts);
        if (_copy.IsCopy)
            _prompts.Add(Ui.Caption("Clients start a copy in " + Path.GetDirectoryName(_copy.Target) +
                ". Open a newer version once, then restart the client to use it."));
        _list.Enabled = false;
    }

    public override async void OnActivated() => await ReloadAsync();

    private string? ChooseFolder(string? current)
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "Package folder for this AI client, with its subfolders",
            UseDescriptionForTitle = true,
            InitialDirectory = current ?? ""
        };
        return picker.ShowDialog(FindForm()) == DialogResult.OK ? picker.SelectedPath : null;
    }

    private void SaveSkill(Action<string, Color> message)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Save the IntunePrepTool skill", FileName = "intunepreptool.zip",
            Filter = "Skill to upload (*.zip)|*.zip|Only the instructions (*.md)|*.md"
        };
        if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
        try
        {
            AiProfileManager.SaveSkill(dialog.FileName);
            message("Skill saved as " + Path.GetFileName(dialog.FileName) + ". " + (message == _other.Message ? "Add it to your AI tool. A tool without skills can use the text of SKILL.md as instructions." : "In Claude, open Plugins and choose Add, Upload plugin."), Theme.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message("The skill could not be saved: " + ex.Message, Theme.Danger);
        }
    }

    private bool Pick(AiClientCard card)
    {
        if (_choose(card.Root) is not { } path) return false;
        card.SelectFolder(path);
        return true;
    }

    private void Busy(bool busy)
    {
        _busy = busy;
        if (_refresh is { IsDisposed: false }) _refresh.Enabled = !busy;
        _list.Enabled = !busy;
    }

    private async Task ReloadAsync()
    {
        if (_busy) return;
        Busy(true);
        try { await ReadProfilesAsync(); }
        finally { if (!IsDisposed) Busy(false); }
    }

    private async Task ReadProfilesAsync(AiClientCard? changed = null)
    {
        var (available, libraries) = await Task.Run(() => (AiServerProbe.Available(_server), _libraries()));
        if (IsDisposed) return;
        _other.ShowLibrary(libraries);
        _note.Text = available
            ? "Claude has two entries: the Windows app and the command line keep their own settings. Codex and Copilot share one optional skill."
            : "IntunePrepTool cannot be started from this location. Move it to a normal folder on a local drive.";
        _note.ForeColor = available ? Theme.TextSecondary : Theme.Warning;
        var saved = new List<AiPromptCard.Profile>();
        foreach (var card in _cards)
        {
            card.Prompts.Visible = false;
            try
            {
                var (location, status) = await Task.Run(() =>
                {
                    var location = _locate(card.Client);
                    return (location, location.Override is null ? _manager.Inspect(card.Client) : null);
                });
                if (IsDisposed) return;
                card.ShowProfile(location, status, available, changed is not null && card != changed, _copy.Target, libraries);
                if (available && status is { Server: AiFileStatus.Managed, PackageRoot: { } root } &&
                    string.Equals(status.ServerPath, _copy.Target, StringComparison.OrdinalIgnoreCase))
                {
                    saved.Add(new(card.Client, card.ClientTitle, root, status.Access, status.Library));
                    card.Prompts.Visible = true;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (IsDisposed) return;
                card.Block("Cannot read this profile. Check file permissions and configuration syntax, then refresh.");
            }
        }
        _prompts.SetProfiles(saved, changed?.Client);
    }

    private async Task PrepareAsync(AiClientCard card)
    {
        if (_busy || (card.Root is null && !Pick(card))) return;
        var root = card.Root!;
        var access = (AiAccess)card.Access.SelectedIndex;
        var library = card.Library.Value;
        Busy(true);
        try
        {
            var sample = await Task.Run(() =>
            {
                if (!AiServerProbe.Available(_server)) throw new FileNotFoundException();
                var setup = _manager.ManualSetup(card.Client, _copy.Target, root, access, library);
                _copy.Refresh();
                if (!File.Exists(_copy.Target)) throw new FileNotFoundException();
                return setup;
            });
            if (IsDisposed) return;
            card.ShowExample(sample.Path, sample.Settings, _copy.Target, sample.Arguments);
            card.Message("Example only. No client settings were changed. If intunepreptool already exists, do not add a second entry.", Theme.TextSecondary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!IsDisposed) card.Message("Check the local package folder and the program location, then try again.", Theme.Danger);
        }
        finally { if (!IsDisposed) Busy(false); }
    }

    private async Task ApplyAsync(AiClientCard card, bool remove)
    {
        if (_busy || (!remove && card.Root is null && !Pick(card))) return;
        Busy(true);
        var root = card.Root;
        var skill = card.Skill.Checked;
        var access = (AiAccess)card.Access.SelectedIndex;
        var library = card.Library.Value;
        try
        {
            await Task.Run(() =>
            {
                if (remove) _manager.Remove(card.Client);
                else
                {
                    if (!AiServerProbe.Available(_server)) throw new FileNotFoundException();
                    _copy.Refresh();
                    _manager.Install(card.Client, _copy.Target, root!, skill, access, library);
                }
            });
            if (IsDisposed) return;
            await ReadProfilesAsync(card);
            if (!IsDisposed && !card.Blocked)
                card.Message(remove ? "MCP registration removed. Fully quit and restart this client to disconnect it."
                    : card.Client == AiClient.ClaudeDesktop ? "Registration saved. Quit Claude with its icon near the clock (closing the window is not enough) and start it again. Then use Save skill." +
                        Environment.NewLine + "Saved in " + AiProfileManager.ClaudeAppFolder(_home)
                    : "Registration saved. Restart the client and choose Example prompts to verify access.", Theme.Success);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsDisposed) return;
            card.Message(ex switch
            {
                ArgumentException => "Select an existing folder on a local drive. Drive roots and links are not supported.",
                InvalidOperationException => "Registration or skill conflict. Refresh, or connect without installing the skill.",
                DirectoryNotFoundException => "The Claude app was not found. Install it, start it once and refresh.",
                AggregateException => "Could not restore every change. Check the client settings before retrying.",
                _ => "Could not save this profile. Check permissions, close the client and refresh."
            }, Theme.Danger);
        }
        finally { if (!IsDisposed) Busy(false); }
    }

    private async Task ProbeAsync(AiClientCard card)
    {
        if (_busy || card.Root is not { } root) return;
        Busy(true);
        card.Message("Contacting the local server…", Theme.TextSecondary);
        try
        {
            var token = _stop.Token;
            var saved = await Task.Run(() => _manager.Inspect(card.Client), token);
            if (IsDisposed) return;
            if (saved.Server != AiFileStatus.Managed ||
                !string.Equals(saved.ServerPath, _copy.Target, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(saved.PackageRoot, root, StringComparison.OrdinalIgnoreCase) ||
                saved.Access != (AiAccess)card.Access.SelectedIndex || !card.Library.Outdated && saved.Library != card.Library.Value)
            {
                card.Message("The saved connection differs from this selection. Refresh or save the connection before testing.", Theme.Warning);
                return;
            }
            var version = await Task.Run(() => AiServerProbe.CheckAsync(_copy.Target, root, saved.Access, saved.Library, token), token);
            var access = saved.Access switch
            {
                AiAccess.Read => "Read only. For Word documents select Create, build and test and click Update.",
                AiAccess.Build => "Word documentation and builds available.",
                _ => "Word documentation, builds and upload requests available."
            } + (saved.Library is not { } library ? "" : library.Add && saved.Access == AiAccess.Read ? " It can search the library. Adding also needs Create, build and test."
                : library.Add ? " It can search the library and add packages." : " It can search the library.");
            if (!IsDisposed) card.Message($"Local server {version} responded. {access} Verify access in the client.", Theme.Success);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsDisposed) card.Message(ex is OperationCanceledException
                ? "Server did not respond within 12 seconds." : "Server test failed. Check the local server files and package folder.", Theme.Danger);
        }
        finally { if (!IsDisposed) Busy(false); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            _stop.Cancel();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
