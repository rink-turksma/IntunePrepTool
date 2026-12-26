using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

internal sealed class AiClientCard : StackCard
{
    internal AiClient Client { get; }
    internal string? Root { get; private set; }
    internal bool Blocked { get; private set; }
    internal readonly ModernButton Connect = new("Connect", ButtonVariant.Primary, Icons.Link);
    internal readonly ModernButton Folder = new("Choose folder", ButtonVariant.Secondary, Icons.FolderOpen);
    internal readonly ModernButton Test = new("Test server", ButtonVariant.Secondary, Icons.Check);
    internal readonly ModernButton Remove = new("Remove", ButtonVariant.Subtle, Icons.Delete);
    internal readonly ModernCheckBox Skill = new("Include skill");
    internal readonly ModernButton SaveSkill = new("Save skill…", ButtonVariant.Secondary, Icons.Save);
    internal readonly ModernComboBox Access = new() { Width = S(200), AccessibleName = "What this client may do" };
    private readonly Pill _server = new("Checking…");
    private readonly Pill _skill = new("Skill");
    private readonly Label _location = Ui.Caption("");
    private readonly Label _path = Ui.Secondary("");
    private readonly Label _feedback = Ui.Secondary("");
    private readonly ToolTip _tip = new();
    private bool _canTest;
    private bool _selected;

    internal AiClientCard(AiClient client)
    {
        Client = client;
        Name = client.ToString();
        Padding = new Padding(S(18), S(12), S(18), S(12));
        Margin = new Padding(0, 0, 0, S(10));
        var title = client switch
        {
            AiClient.ClaudeCode => "Claude Code",
            AiClient.Codex => "OpenAI Codex",
            AiClient.CopilotCli => "GitHub Copilot",
            AiClient.ClaudeDesktop => "Claude app",
            _ => throw new ArgumentOutOfRangeException(nameof(client))
        };
        var heading = Ui.Row(S(4));
        heading.WrapContents = true;
        heading.Controls.Add(Ui.Section(title).With(l => l.Margin = new Padding(0, 0, S(14), 0)));
        heading.Controls.AddRange([_server, _skill, _location.With(l => l.Margin = new Padding(S(6), S(5), 0, 0))]);
        Add(heading);
        Add(_path.With(l => l.Margin = new Padding(0, 0, 0, S(10))));
        var actions = Ui.Row();
        actions.WrapContents = true;
        actions.Controls.AddRange([Folder, Access.With(a => a.Margin = new Padding(0, S(2), S(12), 0)), AiProfileManager.ReadsSkillFolder(client) ? Skill : SaveSkill, Connect, Test, Remove]);
        Access.Items.AddRange(["Read only", "Create, build and test", "Also ask for uploads"]);
        Access.SelectedIndex = 0;
        _tip.SetToolTip(Access, "Create, build and test: new packages and versions in the folder, tests in Windows Sandbox. Also ask for uploads: IntunePrepTool opens its upload window and you decide there.");
        Add(actions);
        Add(_feedback.With(l => { l.Margin = new Padding(0, S(7), 0, 0); l.Visible = false; }));
    }

    internal void Message(string text, Color color)
    {
        _feedback.Text = text;
        _feedback.ForeColor = color;
        _feedback.Visible = text.Length > 0;
    }

    internal void Block(string message)
    {
        Blocked = true;
        _server.Set("Unavailable", Theme.Warning, Theme.WarningSubtle);
        _skill.Visible = false;
        _path.Visible = false;
        Connect.Enabled = Folder.Enabled = Test.Enabled = Skill.Enabled = Access.Enabled = false;
        Remove.Visible = false;
        Message(message, Theme.Warning);
    }

    internal void SelectFolder(string path)
    {
        _selected = true;
        Root = path;
        ShowFolder();
        Message("Folder selected. Choose " + Connect.Text + " to save it.", Theme.Accent);
    }

    private void ShowFolder()
    {
        _path.Text = Root is null ? "Choose a package folder or select Connect to browse." : "Package folder   " + Root;
        Test.Enabled = Root is not null && _canTest;
    }

    internal void ShowProfile(AiClientLocation location, AiProfileStatus? status, bool available, bool preserve,
        string serverPath)
    {
        var app = Client == AiClient.ClaudeDesktop;
        _location.Text = app ? location.Path is null ? "App not found on this PC" : "Chat, Cowork and Code in the Windows app"
            : location.Path is null ? location.App ? "App found, CLI not found on PATH" : "CLI not found on PATH"
            : string.IsNullOrWhiteSpace(location.Version) ? "CLI detected" : "CLI " + location.Version;
        if (location is { App: true, Path: not null }) _location.Text += " · App found";
        _tip.SetToolTip(_location, location.Path ?? (app ? "Install the Claude app and start it once, then refresh." : "Install the client or check PATH, then refresh."));
        available &= !app || location.Path is not null;
        if (status is null)
        {
            Block($"{location.Override} selects a custom profile. Only the default location is supported.");
            return;
        }

        Blocked = status.Server is AiFileStatus.Modified or AiFileStatus.External;
        var managed = status.Server == AiFileStatus.Managed;
        var moved = managed && !string.Equals(status.ServerPath, serverPath, StringComparison.OrdinalIgnoreCase);
        var label = status.Server switch
        {
            AiFileStatus.Managed when moved => "Update path",
            AiFileStatus.Managed => status.Access switch { AiAccess.Upload => "Build and upload requests", AiAccess.Build => "Read, build and test", _ => "Read-only" },
            AiFileStatus.External => "External registration",
            AiFileStatus.Modified => "Registration edited",
            AiFileStatus.Missing => "Registration missing",
            _ => "Not connected"
        };
        var kind = managed && !moved ? StatusKind.Success :
            status.Server == AiFileStatus.Absent ? StatusKind.Neutral : StatusKind.Warning;
        var (_, fore, back) = StatusIcon.Style(kind);
        _server.Set(label, fore, back);
        _tip.SetToolTip(_server, status.ServerPath ?? serverPath);
        _skill.Visible = !app;
        var ownSkill = status.Skill is AiFileStatus.Modified or AiFileStatus.External;
        var skillLabel = status.Skill switch
        {
            AiFileStatus.Managed when status.Shared => "Shared skill",
            AiFileStatus.Managed => "Skill installed",
            AiFileStatus.Modified => "Skill edited",
            AiFileStatus.External => "Existing skill",
            AiFileStatus.Missing => "Skill missing",
            _ => "No skill"
        };
        _skill.Set(skillLabel, status.Skill == AiFileStatus.Managed ? Theme.Accent : Theme.TextSecondary,
            status.Skill == AiFileStatus.Managed ? Theme.AccentSubtle : Theme.NeutralSubtle);

        if (!preserve || !_selected)
        {
            Root = status.PackageRoot;
            _selected = false;
        }
        if (!preserve || ownSkill)
            Skill.Checked = !ownSkill && (status.Server == AiFileStatus.Absent || status.SkillRequested);
        if (!preserve) Access.SelectedIndex = (int)status.Access;
        Access.Enabled = available && !Blocked;
        _path.Visible = !Blocked;
        Connect.Text = status.Server == AiFileStatus.Absent ? "Connect" : "Update";
        Folder.Enabled = Connect.Enabled = available && !Blocked;
        // The entire page is disabled during refresh. Reading a child Enabled value here
        // would include the parent's temporary state and leave the checkbox disabled.
        Skill.Enabled = available && !Blocked && !ownSkill;
        Remove.Visible = managed || status.Server == AiFileStatus.Missing;
        _canTest = available && !Blocked && !moved;
        ShowFolder();
        if (Blocked) Message("IntunePrepTool will leave this registration unchanged. Review it in your client settings.", Theme.Warning);
        else if (moved) Message("The registered server path differs. Choose Update to use this copy of IntunePrepTool.", Theme.Warning);
        else if (ownSkill) Message("Your existing skill will be preserved.", Theme.TextSecondary);
        else if (!preserve) Message("", Theme.TextSecondary);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
