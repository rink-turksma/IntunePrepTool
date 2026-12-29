using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

/// <summary>Examples use saved registrations only. A preview never calls an MCP tool.</summary>
internal sealed class AiPromptCard : StackCard
{
    internal sealed record Profile(AiClient Client, string Title, string Root, AiAccess Access)
    {
        public override string ToString() => Title;
    }

    private const string ListPrompt = "Use IntunePrepTool to list the packages in its folder.";
    private const string Summary = "Summarize package";
    private const string Word = "Create Word document";
    internal readonly ModernComboBox Client = new() { AccessibleName = "AI client", Width = S(190) };
    internal readonly ModernComboBox TaskChoice = new() { AccessibleName = "Prompt action", Width = S(222) };
    internal readonly ModernComboBox Package = new() { AccessibleName = "Recent package" };
    internal readonly Label Preview = Ui.Text(ListPrompt, Theme.Mono, Theme.Text);
    private readonly Label _hint = Ui.Secondary("");
    private readonly ModernButton _copy = new("Copy prompt", ButtonVariant.Secondary, Icons.Copy);
    private int _revision;
    internal bool Loading { get; private set; }

    internal AiPromptCard(ScrollStack page)
    {
        Padding = new Padding(S(18), S(12), S(18), S(12));
        Add(Ui.Section("Example prompts"));
        Add(Ui.Secondary("Restart the client after connecting. Choose a prompt and paste it into that client. Copying a prompt does not run it."));
        var choices = Ui.Row(S(4));
        choices.WrapContents = true;
        Client.Margin = new Padding(0, 0, S(10), S(4));
        choices.Controls.AddRange([Client, TaskChoice]);
        Add(choices);
        Add(Package);
        Add(_hint);
        Add(Preview.With(l => l.Margin = new Padding(0, S(6), 0, S(10))));
        Add(_copy, false);
        Client.SelectedIndexChanged += async (_, _) =>
        {
            await LoadPackagesAsync();
            // The package picker adds height after the first scroll. Keep Copy prompt in view.
            if (!IsDisposed && ContainsFocus && !Loading) page.ScrollControlIntoView(this);
        };
        TaskChoice.SelectedIndexChanged += (_, _) => UpdatePreview();
        Package.SelectedIndexChanged += (_, _) => UpdatePreview();
        _copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(Preview.Text); _copy.Text = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { _copy.Text = "Clipboard busy · Retry"; }
        };
    }

    internal void SetProfiles(List<Profile> saved, AiClient? changed)
    {
        var previous = Client.SelectedItem as Profile;
        var preferred = changed ?? previous?.Client;
        var first = Client.Items.Count == 0;
        Client.Items.Clear();
        Client.Items.AddRange([.. saved, "Manual / other client"]);
        var index = saved.FindIndex(p => p.Client == preferred);
        Client.SelectedIndex = index >= 0 ? index : first ? 0 : saved.Count;
    }

    internal void SelectClient(AiClient client)
    {
        if (Client.Items.OfType<Profile>().FirstOrDefault(p => p.Client == client) is { } profile)
            Client.SelectedItem = profile;
    }

    private async Task LoadPackagesAsync()
    {
        var revision = ++_revision;
        Loading = false;
        Package.Items.Clear();
        TaskChoice.Items.Clear();
        TaskChoice.Items.Add("List packages");
        TaskChoice.SelectedIndex = 0;
        UpdatePreview();
        if (Client.SelectedItem is not Profile profile)
        {
            _hint.Text = "Manual connections can use the list prompt. Choose a saved connection for package examples.";
            return;
        }

        Loading = true;
        _hint.Text = "Looking for recent packages…";
        // Switching clients or refreshing must invalidate any outstanding lookup, even for the same folder.
        var names = await Task.Run(() => PackageFolder.Resolve(profile.Root) is { } root
            ? PackageFolder.Packages(root, 20) : null);
        if (IsDisposed || revision != _revision) return;
        Loading = false;
        if (names is not { Count: > 0 })
        {
            _hint.Text = names is null ? "Saved folder unavailable. Check the connection and refresh."
                : "No saved packages found. Save a package in this client's folder and refresh.";
            return;
        }

        Package.Items.AddRange([.. names]);
        Package.SelectedIndex = 0;
        TaskChoice.Items.Add(Summary);
        if (profile.Access >= AiAccess.Build) TaskChoice.Items.Add(Word);
        TaskChoice.SelectedItem = Summary;
        _hint.Text = "Up to 20 recent packages in the saved folder. " + (profile.Access == AiAccess.Read
            ? "For Word documents, choose Create, build and test and click Update."
            : "Word documents use your configured template and are saved beside the package.");
    }

    private void UpdatePreview()
    {
        _copy.Text = "Copy prompt";
        var action = TaskChoice.SelectedItem as string;
        Package.Visible = action is Summary or Word;
        Preview.Text = (action, Package.SelectedItem) switch
        {
            (Summary, string path) => $"Use IntunePrepTool (ipt_inspect) to summarize \"{path}\" and list missing settings.",
            (Word, string path) => $"Use IntunePrepTool (ipt_document) to create the Word documentation for \"{path}\" using my configured template.",
            _ => ListPrompt
        };
    }
}
