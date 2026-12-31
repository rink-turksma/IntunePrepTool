using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

internal sealed class AiClientCard : StackCard
{
    internal AiClient Client { get; }
    private readonly string _title;
    internal string? Root { get; private set; }
    internal bool Blocked { get; private set; }
    internal readonly ModernButton Connect = new("Connect", ButtonVariant.Primary, Icons.Link);
    internal readonly ModernButton Folder = new("Choose folder", ButtonVariant.Secondary, Icons.FolderOpen);
    internal readonly ModernButton Test = new("Test server", ButtonVariant.Secondary, Icons.Check);
    internal readonly ModernButton Remove = new("Remove MCP", ButtonVariant.Subtle, Icons.Delete);
    internal readonly ModernButton ConfirmRemove = new("Confirm removal", ButtonVariant.Danger);
    internal readonly ModernButton Manual = new("Manual setup", ButtonVariant.Subtle);
    internal readonly ModernButton Prompts = new("Example prompts", ButtonVariant.Subtle, Icons.Copy) { Visible = false };
    internal string ClientTitle => _title;
    internal readonly ModernButton Prepare = new("Show settings", ButtonVariant.Secondary);
    private readonly ModernButton _copySettings = new("Copy settings", ButtonVariant.Secondary, Icons.Copy);
    private readonly Label _instructions = Ui.Secondary("");
    private readonly TextBox _destination = new()
    {
        ReadOnly = true, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Horizontal,
        BackColor = Theme.Surface, ForeColor = Theme.Text, Font = Theme.Body, BorderStyle = BorderStyle.None,
        AccessibleName = "Command and configuration location", Margin = new Padding(0, S(6), 0, 0)
    };
    private readonly Label _removal = Ui.Secondary("");
    private readonly FlowLayoutPanel _confirm = Ui.Row();
    private readonly FlowLayoutPanel _setup = Ui.Row();
    internal readonly TextBox Example = new()
    {
        ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = Theme.Mono,
        BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, BorderStyle = BorderStyle.None,
        Height = S(148), AccessibleName = "Manual MCP settings", Margin = new Padding(0, S(6), 0, S(6))
    };
    internal readonly ModernCheckBox Skill = new("Include skill");
    internal readonly ModernButton SaveSkill = new("Save skill…", ButtonVariant.Secondary, Icons.Save);
    internal readonly ModernComboBox Access = new() { Width = S(200), AccessibleName = "What this client may do" };
    internal readonly AiLibraryChoice Library = new();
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
        _title = client switch
        {
            AiClient.ClaudeCode => "Claude Code",
            AiClient.Codex => "OpenAI Codex",
            AiClient.CopilotCli => "GitHub Copilot",
            AiClient.ClaudeDesktop => "Claude app",
            _ => throw new ArgumentOutOfRangeException(nameof(client))
        };
        var heading = Ui.Row(S(4));
        heading.WrapContents = true;
        heading.Controls.Add(Ui.Section(_title).With(l => l.Margin = new Padding(0, 0, S(14), 0)));
        heading.Controls.AddRange([_server, _skill, _location.With(l => l.Margin = new Padding(S(6), S(5), 0, 0))]);
        Add(heading);
        Add(_path.With(l => l.Margin = new Padding(0, 0, 0, S(10))));
        var actions = Ui.Row();
        actions.WrapContents = true;
        actions.Controls.AddRange([Folder, Access.With(a => a.Margin = new Padding(0, S(2), S(12), 0)), AiProfileManager.ReadsSkillFolder(client) ? Skill : SaveSkill, Connect, Test]);
        Access.Items.AddRange(["Read only", "Create, build and test", "Also ask for uploads"]);
        Access.SelectedIndex = 0;
        _tip.SetToolTip(Access, "Create, build and test includes Word documentation. Also ask for uploads lets the client request your approval in IntunePrepTool.");
        Add(actions);
        Add(Library);
        var management = Ui.Row();
        management.WrapContents = true;
        management.Controls.AddRange([Manual, Prompts, Remove]);
        Add(management);
        _instructions.Text = "1. Choose a package folder and access level above, then select Show settings. " +
            "Use manual setup only once per client. Leave other servers in place." + Environment.NewLine +
            (client == AiClient.Codex
                ? "2. In Settings → MCP servers → Add server, choose STDIO. Enter intunepreptool, the command and each argument separately. Or add the TOML section to your config file."
                : $"2. Quit {(client == AiClient.ClaudeDesktop ? "Claude from the system tray" : _title)}. Use the JSON for an empty file. In an existing file, merge only intunepreptool into mcpServers, creating mcpServers if needed.") +
            Environment.NewLine + "3. Save, restart and ask “Use ipt_info to list the available tools.” To disconnect a manual setup, remove only intunepreptool in the client and restart.";
        _instructions.UseMnemonic = false;
        _path.UseMnemonic = false;
        Add(_instructions);
        Add(_destination);
        Add(Example);
        _setup.WrapContents = true;
        _setup.Controls.AddRange([Prepare, _copySettings]);
        Add(_setup);
        Add(_removal);
        var cancel = new ModernButton("Cancel");
        _confirm.Controls.AddRange([ConfirmRemove, cancel]);
        Add(_confirm);
        Manual.Click += (_, _) => ShowOptions(manual: !_setup.Visible);
        Remove.Click += (_, _) => ShowOptions(remove: true);
        cancel.Click += (_, _) => ShowOptions();
        Access.SelectedIndexChanged += (_, _) => ClearExample();
        Library.Changed += ClearExample;
        _copySettings.Click += (_, _) =>
        {
            try { Clipboard.SetText(Example.Text); _copySettings.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { _copySettings.Text = "Clipboard busy · Retry"; }
        };
        ShowOptions();
        Add(_feedback.With(l => { l.Margin = new Padding(0, S(7), 0, 0); l.Visible = false; }));
    }

    private void ShowOptions(bool manual = false, bool remove = false)
    {
        ClearExample();
        Manual.Text = manual ? "Hide setup" : "Manual setup";
        _instructions.Visible = _setup.Visible = manual;
        _removal.Visible = _confirm.Visible = remove;
    }

    private void ClearExample()
    {
        if (Example.TextLength > 0) Message("", Theme.TextSecondary);
        Example.Visible = _destination.Visible = _copySettings.Visible = false;
        Example.Clear();
        _destination.Text = "";
        _copySettings.Text = Client == AiClient.Codex ? "Copy TOML" : "Copy JSON";
    }

    internal void ShowExample(string path, string settings, string command, string[] arguments)
    {
        _destination.Text = Client == AiClient.Codex
            ? $"Command\r\n{command}\r\nArguments (one per line)\r\n{string.Join("\r\n", arguments)}\r\nAlternative TOML file\r\n{path}"
            : $"Configuration file\r\n{path}";
        _destination.Height = _destination.Lines.Length * _destination.Font.Height + SystemInformation.HorizontalScrollBarHeight + S(6);
        _destination.Select(0, 0);
        Example.Text = settings;
        Example.Select(0, 0);
        _destination.Visible = Example.Visible = _copySettings.Visible = true;
    }

    internal void Message(string text, Color color)
    {
        _feedback.Text = text;
        _feedback.ForeColor = color;
        _feedback.Visible = text.Length > 0;
    }

    internal void Block(string message)
    {
        ShowOptions();
        Blocked = true;
        _server.Set("Unavailable", Theme.Warning, Theme.WarningSubtle);
        _skill.Visible = false;
        _path.Visible = false;
        Connect.Enabled = Folder.Enabled = Test.Enabled = Skill.Enabled = Access.Enabled = Library.Enabled = false;
        Remove.Enabled = Prepare.Enabled = false;
        Message(message, Theme.Warning);
    }

    internal void SelectFolder(string path)
    {
        ClearExample();
        _selected = true;
        Root = path;
        ShowFolder();
        Message(_setup.Visible ? "" : Blocked ? "Select Manual setup to view the settings." :
            "Folder selected. Choose " + Connect.Text + " to save it.", Theme.Accent);
    }

    private void ShowFolder()
    {
        _path.Text = Root is null ? "Choose a package folder or select Connect to browse." : "Package folder   " + Root;
        Test.Enabled = Root is not null && _canTest;
    }

    internal void ShowProfile(AiClientLocation location, AiProfileStatus? status, bool available, bool preserve,
        string serverPath, AiLibrarySource libraries)
    {
        ShowOptions();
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
        if (!preserve) Library.Show(libraries, status.Library);
        Library.Enabled = Access.Enabled = Prepare.Enabled = Folder.Enabled = available;
        _path.Visible = true;
        Connect.Text = status.Server == AiFileStatus.Absent ? "Connect" : "Update";
        Connect.Enabled = available && !Blocked;
        // The entire page is disabled during refresh. Reading a child Enabled value here
        // would include the parent's temporary state and leave the checkbox disabled.
        Skill.Enabled = available && !Blocked && !ownSkill;
        Remove.Enabled = managed || status.Server == AiFileStatus.Missing;
        _tip.SetToolTip(Remove, "Removes the MCP registration managed by IntunePrepTool for this client only.");
        _removal.Text = $"Disconnect {_title}? Packages and other clients stay in place. " +
            (status.Shared && status.Skill == AiFileStatus.Managed ? "The shared skill stays installed." :
             status.SkillRequested && status.Skill == AiFileStatus.Managed ? "The unused IntunePrepTool skill will also be removed." :
             "No skill will be removed.");
        _canTest = available && managed && !moved;
        ShowFolder();
        if (Blocked) _path.Text = Root is null ? "Use Manual setup to review the settings for this client." : "Package folder   " + Root;
        if (Root is null && status.Server is AiFileStatus.Absent or AiFileStatus.Missing &&
            status.Skill is AiFileStatus.Managed or AiFileStatus.External or AiFileStatus.Modified)
            _path.Text = $"Skill found. Select {Connect.Text} to register the MCP server, then restart the client.";
        if (Blocked) Message("Remove or edit this entry in the client itself. IntunePrepTool leaves manual and edited registrations unchanged.", Theme.Warning);
        else if (moved) Message("The registered server path differs. Choose Update to use this copy of IntunePrepTool.", Theme.Warning);
        else if (Library.Outdated && !preserve) Message("This client may use another library than the current one. Choose what it may do here and select Update.", Theme.Warning);
        else if (ownSkill) Message("Your existing skill will be preserved.", Theme.TextSecondary);
        else if (!preserve) Message("", Theme.TextSecondary);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
