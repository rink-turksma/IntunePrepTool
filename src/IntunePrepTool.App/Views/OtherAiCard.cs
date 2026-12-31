using System.Net;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;
using IntunePrepTool.Mcp;

namespace IntunePrepTool.App.Views;

/// <summary>The server that the user started for another AI tool. It runs until the user stops it or closes IntunePrepTool.</summary>
internal static class LocalAiServer
{
    private static McpHttpServer? _running;
    public static bool Running => _running is not null;

    public static async Task StartAsync(LocalServerSettings settings)
    {
        await StopAsync();
        _running = await Task.Run(() => McpHttpServer.Start(settings.PackageRoot!, settings.Access, settings.Port, settings.Key, settings.Library));
    }

    public static async Task StopAsync()
    {
        if (_running is not { } server) return;
        _running = null;
        await Task.Run(async () => await server.DisposeAsync());
    }
}

/// <summary>A connection for an AI tool that is not in the list: settings to copy, the skill as a file, and a server to start here.</summary>
internal sealed class OtherAiCard : StackCard
{
    internal readonly ModernButton Folder = new("Choose folder", ButtonVariant.Secondary, Icons.FolderOpen);
    internal readonly ModernComboBox Access = new() { Width = S(200), AccessibleName = "What this AI tool may do" };
    internal readonly ModernButton CopySettings = new("Copy settings", ButtonVariant.Secondary, Icons.Copy);
    internal readonly ModernButton SaveSkill = new("Save skill…", ButtonVariant.Secondary, Icons.Save);
    internal readonly ModernButton Start = new("Start server", ButtonVariant.Primary, Icons.Link);
    internal readonly ModernButton CopyAddress = new("Copy address and key", ButtonVariant.Secondary, Icons.Copy);
    internal readonly ModernButton NewKey = new("New key", ButtonVariant.Subtle, Icons.Refresh);
    internal readonly AiLibraryChoice Library = new();
    private readonly Pill _state = new("Server stopped");
    private readonly Label _path = Ui.Secondary("");
    private readonly Label _feedback = Ui.Secondary("");
    private readonly ToolTip _tip = new();
    private readonly string _home;
    private readonly AiServerCopy _copy;
    private readonly LocalServerSettings _settings;

    /// <summary>What was copied last, also when the clipboard was busy.</summary>
    internal string Copied { get; private set; } = "";

    internal OtherAiCard(string home, AiServerCopy copy, Func<bool> available, Func<string?, string?> choose, Action<Action<string, Color>> saveSkill)
    {
        (_home, _copy) = (home, copy);
        _settings = LocalServerSettings.Load(home);
        Padding = new Padding(S(18), S(12), S(18), S(12));
        Margin = new Padding(0, 0, 0, S(10));
        var heading = Ui.Row(S(4));
        heading.WrapContents = true;
        heading.Controls.Add(Ui.Section("Other AI tool").With(l => l.Margin = new Padding(0, 0, S(14), 0)));
        heading.Controls.AddRange([_state, Ui.Caption("Any tool that supports MCP").With(l => l.Margin = new Padding(S(6), S(5), 0, 0))]);
        Add(heading);
        Add(Ui.Secondary("Most tools start the server themselves: choose a folder, copy the settings and paste them into the MCP settings of that tool. " +
            "For a tool that only takes an address, start the server here. It answers only programs on this PC that have the key, until you stop it or close IntunePrepTool."));
        Add(_path.With(l => l.Margin = new Padding(0, S(6), 0, S(10))));
        Access.Items.AddRange(["Read only", "Create, build and test", "Also ask for uploads"]);
        Access.SelectedIndex = (int)_settings.Access;
        var first = Ui.Row(S(6));
        first.WrapContents = true;
        first.Controls.AddRange([Folder, Access.With(a => a.Margin = new Padding(0, S(2), S(12), 0)), CopySettings, SaveSkill]);
        Add(first);
        Add(Library);
        var second = Ui.Row();
        second.WrapContents = true;
        second.Controls.AddRange([Start, CopyAddress, NewKey]);
        Add(second);
        Add(_feedback.With(l => { l.Margin = new Padding(0, S(7), 0, 0); l.Visible = false; }));
        _tip.SetToolTip(CopySettings, "The command and arguments as JSON, in the form that most tools use.");
        _tip.SetToolTip(CopyAddress, "The address and the key as JSON. Treat the key as a password.");
        _tip.SetToolTip(NewKey, "Tools with the old key lose access.");

        Folder.Click += (_, _) =>
        {
            if (choose(_settings.PackageRoot) is not { } path) return;
            if (PackageFolder.Resolve(path) is not { } root)
            {
                Message("Select an existing folder on a local drive. Drive roots and links are not supported.", Theme.Danger);
                return;
            }
            _settings.PackageRoot = root;
            Changed();
        };
        Access.SelectedIndexChanged += (_, _) =>
        {
            if (_settings.Access == (AiAccess)Access.SelectedIndex) return;
            _settings.Access = (AiAccess)Access.SelectedIndex;
            Changed();
        };
        Library.Changed += () =>
        {
            _settings.Library = Library.Value;
            Changed();
        };
        CopySettings.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!available()) throw new FileNotFoundException();
            await Task.Run(_copy.Refresh);
            Copy(LocalServerSettings.CommandSettings(_copy.Target, _settings.PackageRoot!, _settings.Access, _settings.Library),
                "Settings copied. Paste them into the MCP settings of your AI tool and restart it. Some tools use \"servers\" instead of \"mcpServers\".");
        });
        SaveSkill.Click += (_, _) => saveSkill(Message);
        CopyAddress.Click += (_, _) => Copy(_settings.AddressSettings(), "Address and key copied. The tool can connect while the server runs here.");
        NewKey.Click += async (_, _) => await RunAsync(async () =>
        {
            _settings.NewKey();
            _settings.Save(_home);
            if (LocalAiServer.Running) await LocalAiServer.StartAsync(_settings);
            Message("New key made. Copy the address and key again for your AI tool.", Theme.Success);
        });
        Start.Click += async (_, _) => await RunAsync(async () =>
        {
            if (LocalAiServer.Running)
            {
                await LocalAiServer.StopAsync();
                Message("Server stopped.", Theme.TextSecondary);
                return;
            }
            if (_settings.Key.Length < 32) _settings.NewKey();
            await LocalAiServer.StartAsync(_settings);
            _settings.Save(_home);
            Message($"Server started at {_settings.Address}. Copy the address and key for your AI tool.", Theme.Success);
        });
        ShowState();
    }

    internal void ShowLibrary(AiLibrarySource source)
    {
        Library.Show(source, _settings.Library);
        if (Library.Outdated) Message("This tool may use another library than the current one. Choose again what it may do.", Theme.Warning);
    }

    internal void Message(string text, Color color)
    {
        _feedback.Text = text;
        _feedback.ForeColor = color;
        _feedback.Visible = text.Length > 0;
    }

    /// <summary>A running server keeps what it started with, so that a client never gets more than what is shown.</summary>
    private async void Changed() => await RunAsync(async () =>
    {
        _settings.Save(_home);
        var running = LocalAiServer.Running;
        if (running) await LocalAiServer.StartAsync(_settings);
        Message(running ? "Changed for the running server. Copy the settings again for a tool that starts the server itself." : "Saved. Copy the settings again if you pasted them before.", Theme.TextSecondary);
    });

    private void Copy(string text, string message)
    {
        Copied = text;
        try
        {
            Clipboard.SetText(text);
            Message(message, Theme.Success);
        }
        catch (System.Runtime.InteropServices.ExternalException) { Message("The clipboard is busy. Try again.", Theme.Warning); }
    }

    private async Task RunAsync(Func<Task> action)
    {
        Enabled = false;
        try { await action(); }
        catch (HttpListenerException) { Message($"Port {_settings.Port} is in use by another program. Close that program and try again.", Theme.Danger); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Message("This did not work. Check the package folder and the location of IntunePrepTool.", Theme.Danger);
        }
        finally
        {
            if (!IsDisposed)
            {
                Enabled = true;
                ShowState();
            }
        }
    }

    private void ShowState()
    {
        var ready = _settings.PackageRoot is { } root && PackageFolder.Resolve(root) is not null;
        _path.Text = _settings.PackageRoot is null ? "Choose a package folder first." : "Package folder   " + _settings.PackageRoot + (ready ? "" : "   (not found)");
        CopySettings.Enabled = ready;
        Start.Enabled = ready || LocalAiServer.Running;
        Start.Text = LocalAiServer.Running ? "Stop server" : "Start server";
        CopyAddress.Enabled = NewKey.Enabled = _settings.Key.Length >= 32;
        var (_, fore, back) = StatusIcon.Style(LocalAiServer.Running ? StatusKind.Success : StatusKind.Neutral);
        _state.Set(LocalAiServer.Running ? "Server running" : "Server stopped", fore, back);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
