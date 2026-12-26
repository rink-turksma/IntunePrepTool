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
    private readonly List<AiClientCard> _cards = [];
    private readonly OtherAiCard _other;
    private readonly CancellationTokenSource _stop = new();
    private ModernButton? _refresh;
    private readonly Label _note = Ui.Secondary("");
    private readonly Label _prompt = Ui.Text(NoPackage, Theme.Mono, Theme.Text);
    private const string NoPackage = "Use IntunePrepTool to list the packages in its folder.";
    private readonly ScrollStack _list = new();
    private bool _busy;

    public override string Title => "AI skills";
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
        Func<string?, string?>? choose = null)
    {
        _home = home;
        _manager = new AiProfileManager(home);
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
            "With Create, build and test, a client can also make packages and new versions in that folder, create .intunewin files and test them in Windows Sandbox. " +
            "Existing packages are not overwritten and nothing is installed on this PC. With Also ask for uploads, a client can open the upload window with a tested build, or a window with changed assignments. " +
            "Only you can upload or save there."));
        intro.Add(_note);
        foreach (var client in new[] { AiClient.ClaudeDesktop, AiClient.ClaudeCode, AiClient.Codex, AiClient.CopilotCli })
        {
            var card = _list.Add(new AiClientCard(client));
            _cards.Add(card);
            card.Folder.Click += (_, _) => Pick(card);
            card.Connect.Click += async (_, _) => await ApplyAsync(card, false);
            card.Remove.Click += async (_, _) => await ApplyAsync(card, true);
            card.Test.Click += async (_, _) => await ProbeAsync(card);
            card.SaveSkill.Click += (_, _) => SaveSkill(card.Message);
        }

        _other = _list.Add(new OtherAiCard(home, _copy, () => AiServerProbe.Available(_server), current => _choose(current), SaveSkill));

        var help = _list.Add(new StackCard { Padding = new Padding(S(18), S(12), S(18), S(12)) });
        help.Add(Ui.Section("Verify access in your client"));
        help.Add(Ui.Secondary("Restart the client after connecting, then try this prompt. Claude Code and Copilot also need the CLI or app itself. " +
            (_copy.IsCopy ? "Clients start a copy of this program in " + Path.GetDirectoryName(_copy.Target) + ". A newer version replaces it when you open it, and the client uses it after a restart." : "")));
        help.Add(_prompt);
        var copy = new ModernButton("Copy prompt", ButtonVariant.Secondary, Icons.Copy);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(_prompt.Text); copy.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { copy.Text = "Clipboard busy · Retry"; }
        };
        help.Add(copy, false);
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
        var available = await Task.Run(() => AiServerProbe.Available(_server));
        if (IsDisposed) return;
        _note.Text = available
            ? "Claude has two entries: the Windows app and the command line keep their own settings. Codex and Copilot share one optional skill."
            : "IntunePrepTool cannot be started from this location. Move it to a normal folder on a local drive.";
        _note.ForeColor = available ? Theme.TextSecondary : Theme.Warning;
        foreach (var card in _cards)
        {
            try
            {
                var (location, status) = await Task.Run(() =>
                {
                    var location = _locate(card.Client);
                    return (location, location.Override is null ? _manager.Inspect(card.Client) : null);
                });
                if (IsDisposed) return;
                card.ShowProfile(location, status, available, changed is not null && card != changed, _copy.Target);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (IsDisposed) return;
                card.Block("Cannot read this profile. Check file permissions and configuration syntax, then refresh.");
            }
        }
        // An example that works: a package that is really in the folder of a connected client.
        var roots = _cards.Select(c => c.Root).OfType<string>().Distinct().ToArray();
        var package = await Task.Run(() => roots.SelectMany(r => PackageFolder.Packages(r, 1)).FirstOrDefault());
        if (IsDisposed) return;
        _prompt.Text = package is null ? NoPackage : $"Use IntunePrepTool to summarize \"{package}\" and list missing settings.";
    }

    private async Task ApplyAsync(AiClientCard card, bool remove)
    {
        if (_busy || (!remove && card.Root is null && !Pick(card))) return;
        Busy(true);
        var root = card.Root;
        var skill = card.Skill.Checked;
        var access = (AiAccess)card.Access.SelectedIndex;
        try
        {
            await Task.Run(() =>
            {
                if (remove) _manager.Remove(card.Client);
                else
                {
                    if (!AiServerProbe.Available(_server)) throw new FileNotFoundException();
                    _copy.Refresh();
                    _manager.Install(card.Client, _copy.Target, root!, skill, access);
                }
            });
            if (IsDisposed) return;
            await ReadProfilesAsync(card);
            if (!IsDisposed && !card.Blocked)
                card.Message(remove ? "Registration removed. Restart the client to apply the change."
                    : card.Client == AiClient.ClaudeDesktop ? "Registration saved. Quit Claude with its icon near the clock (closing the window is not enough) and start it again. Then use Save skill." +
                        Environment.NewLine + "Saved in " + AiProfileManager.ClaudeAppFolder(_home)
                    : "Registration saved. Restart the client and try the example prompt to verify access.", Theme.Success);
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
            var version = await Task.Run(() => AiServerProbe.CheckAsync(File.Exists(_copy.Target) ? _copy.Target : _server, root, token), token);
            if (!IsDisposed) card.Message($"Local server {version} responded. Verify client access with the example prompt below.", Theme.Success);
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
