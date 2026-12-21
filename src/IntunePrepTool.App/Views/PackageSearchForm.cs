using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Views;

internal sealed class PackageSearchForm : DialogForm
{
    internal CatalogItem? Selected { get; private set; }
    internal bool PinVersion { get; private set; }

    /// <summary>The download to use in a package. Set when the form closes with OK in download mode.</summary>
    internal string? DownloadFolder { get; private set; }
    internal void SetUseDownloadText(string text) { if (_use != null) _use.Text = text; }
    private readonly ModernButton? _use;

    internal PackageSearchForm(CatalogSource source, bool inEditor, string initial = "")
        : this(source, inEditor, initial, null) { }

    internal PackageSearchForm(CatalogSource source, bool inEditor, string initial, string? downloadRoot)
    {
        bool downloading = downloadRoot != null;
        Text = source == CatalogSource.Chocolatey ? "Search Chocolatey Community" :
            source == CatalogSource.Store ? "Search Microsoft Store" : "Search WinGet";
        if (downloading) Text = Text.Replace("Search ", "Download from ");
        Font = Theme.Body;
        Icon = Theme.AppIcon;
        BackColor = Theme.Surface;
        Padding = new Padding(S(20));
        ClientSize = new Size(S(800), S(570));
        MinimumSize = new Size(S(720), downloading ? S(550) : S(460));
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
        foreach (var size in new[] { 40, 48, 36, 0, 94, downloading ? 86 : 0, 48 })
        {
            if (layout.RowStyles.Count == 5 && !downloading) { layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0)); continue; }
            layout.RowStyles.Add(size == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, S(size)));
        }
        Controls.Add(layout);
        layout.Controls.Add(Ui.Text(Text, Theme.Title), 0, 0);
        var header = Ui.Row();
        var input = InputFrame.ForText(out var query, initial, source == CatalogSource.Store ? "Microsoft Store link, product ID or name" : "Name or ID, e.g. 7zip");
        query.AccessibleName = "Package search";
        input.Width = S(405);
        var search = new ModernButton("Search", ButtonVariant.Primary, Icons.Search);
        var versions = new ModernButton("Versions") { Enabled = false };
        header.Controls.AddRange([input, search, versions]);
        layout.Controls.Add(header, 0, 1);
        var status = Ui.Caption("Search the public catalog. Select a result to see its available versions.", S(655));
        layout.Controls.Add(status, 0, 2);
        var results = new ListView
        {
            View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
            Dock = DockStyle.Fill, AccessibleName = "Search results", BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.Surface, ForeColor = Theme.Text
        };
        results.Columns.Add("Name", S(230));
        results.Columns.Add("Package ID", S(265));
        results.Columns.Add("Version", S(148));
        layout.Controls.Add(results, 0, 3);
        var log = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            BackColor = Theme.SurfaceSubtle, ForeColor = Theme.Text, Font = Theme.Mono, AccessibleName = "Catalog output"
        };
        layout.Controls.Add(log, 0, 4);
        var footer = Ui.Row();
        var accept = new ModernButton(downloading ? "Download" : inEditor ? "Use package" : "Copy ID", ButtonVariant.Primary) { Enabled = false };
        var pin = new ModernCheckBox("Pin selected version") { Visible = inEditor || downloading };
        ModernCheckBox? agreements = null;
        ModernButton? open = null;
        string? lastDownload = null;
        if (downloading)
        {
            var options = Ui.Stack();
            var row = Ui.Row(S(4));
            var path = InputFrame.ForText(out var folder, downloadRoot);
            folder.ReadOnly = true;
            path.Width = S(430);
            var browse = new ModernButton("Change folder…");
            browse.Click += (_, _) =>
            {
                using var dialog = new FolderBrowserDialog { InitialDirectory = downloadRoot ?? "" };
                if (dialog.ShowDialog(this) == DialogResult.OK) folder.Text = downloadRoot = dialog.SelectedPath;
            };
            row.Controls.AddRange([path, browse]);
            options.Controls.Add(row);
            agreements = new ModernCheckBox("I accept the package and source agreements for this download");
            options.Controls.Add(agreements);
            layout.Controls.Add(options, 0, 5);
            open = new ModernButton("Open folder") { Enabled = false };
            open.Click += (_, _) =>
            {
                if (!Directory.Exists(lastDownload)) { status.Text = "Download folder unavailable."; return; }
                try { using var explorer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(lastDownload) { UseShellExecute = true }); }
                catch (Exception ex) { status.Text = ex.Message; }
            };
            _use = new ModernButton("Use in a package…", ButtonVariant.Secondary, Icons.Package) { Enabled = false };
            _use.Click += (_, _) =>
            {
                if (!Directory.Exists(lastDownload)) { status.Text = "Download folder unavailable."; return; }
                DownloadFolder = lastDownload;
                DialogResult = DialogResult.OK;
            };
            footer.Controls.AddRange([open, _use]);
            if (source == CatalogSource.Store) status.Text = "Store downloads omit the offline licence. Availability depends on the publisher.";
        }
        var close = new ModernButton("Close") { DialogResult = DialogResult.Cancel };
        footer.Controls.AddRange([accept, pin, close]);
        layout.Controls.Add(footer, 0, 6);
        AcceptButton = search;
        CancelButton = close;
        CancellationTokenSource? active = null;
        FormClosing += (_, _) => active?.Cancel();
        results.SelectedIndexChanged += (_, _) =>
        {
            Selected = results.SelectedItems.Count == 1 ? results.SelectedItems[0].Tag as CatalogItem : null;
            accept.Enabled = versions.Enabled = Selected != null && active == null;
        };
        async Task Run(string? id)
        {
            if (active != null) return;
            using var work = new CancellationTokenSource();
            active = work;
            search.Enabled = versions.Enabled = accept.Enabled = query.Enabled = false;
            Selected = null;
            results.Items.Clear();
            log.Clear();
            pin.Checked = id != null;
            status.Text = "Searching…";
            try
            {
                var response = await PackageSearch.RunAsync(source, id ?? query.Text, id != null, work.Token);
                if (work.IsCancellationRequested || IsDisposed) return;
                log.Text = response.Output;
                results.Items.AddRange(response.Items.Select(item =>
                    new ListViewItem(new[] { item.Name, item.Id, item.Version }) { Tag = item }).ToArray());
                status.Text = $"{response.Items.Count} results" +
                    (response.ExitCode != 0 ? $" · Client exit code {response.ExitCode}. See output below." :
                    response.Items.Count == 0 ? " · See client output below." : "");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!work.IsCancellationRequested && !IsDisposed) status.Text = ex.Message;
            }
            finally
            {
                active = null;
                if (!IsDisposed && !work.IsCancellationRequested) search.Enabled = query.Enabled = true;
            }
        }
        search.Click += async (_, _) => await Run(null);
        versions.Click += async (_, _) => { if (Selected != null) await Run(Selected.Id); };
        accept.Click += async (_, _) =>
        {
            if (Selected == null || active != null) return;
            if (downloadRoot != null)
            {
                using var work = new CancellationTokenSource();
                active = work;
                var options = layout.GetControlFromPosition(0, 5)!;
                _use!.Enabled = search.Enabled = accept.Enabled = versions.Enabled = query.Enabled = results.Enabled = pin.Enabled = options.Enabled = false;
                status.Text = $"Downloading {Selected.Id}… Close to cancel.";
                log.Clear();
                var progress = new Progress<string>(message =>
                {
                    if (!IsDisposed && !work.IsCancellationRequested) log.AppendText(message + Environment.NewLine);
                });
                try
                {
                    lastDownload = await PackageSearch.DownloadAsync(source, Selected.Id, pin.Checked ? Selected.Version : null,
                        downloadRoot, agreements!.Checked, work.Token, progress);
                    if (IsDisposed || work.IsCancellationRequested) return;
                    open!.Enabled = true;
                    status.Text = "Download complete. Use it in a package, or open the folder.";
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!IsDisposed && !work.IsCancellationRequested) status.Text = ex.Message;
                }
                finally
                {
                    active = null;
                    if (!IsDisposed && !work.IsCancellationRequested)
                    {
                        agreements!.Checked = false;
                        search.Enabled = query.Enabled = results.Enabled = pin.Enabled = options.Enabled = true;
                        accept.Enabled = versions.Enabled = Selected != null;
                        _use!.Enabled = lastDownload != null;
                    }
                }
            }
            else if (inEditor)
            {
                PinVersion = pin.Checked;
                DialogResult = DialogResult.OK;
            }
            else
            {
                try { Clipboard.SetText(Selected.Id); status.Text = $"Copied {Selected.Id}"; }
                catch (System.Runtime.InteropServices.ExternalException ex) { status.Text = ex.Message; }
            }
        };
        if (!downloading) results.DoubleClick += (_, _) => accept.PerformClick();
        Shown += (_, _) => query.Focus();
    }
}
