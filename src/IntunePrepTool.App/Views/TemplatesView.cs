using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Documentation;

namespace IntunePrepTool.App.Views;

/// <summary>Settings → Templates: the Word template for the package documentation.</summary>
internal sealed class TemplatesView : AppView
{
    private readonly IShell _shell;
    private readonly Label _name = Ui.Text(string.Empty, Theme.BodyStrong, Theme.Text, S(760));
    private readonly Label _path = Ui.Caption(string.Empty, S(760));
    private readonly InfoBar _message = new() { Visible = false, Width = S(760) };
    private readonly ModernButton _standard = new("Use standard template");

    public TemplatesView(IShell shell)
    {
        _shell = shell;
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, BackColor = Color.Transparent };
        var card = new StackCard { Padding = new Padding(S(24), S(20), S(24), S(20)), Width = S(820) };
        card.Add(Ui.Section("Package documentation"), stretch: false);
        card.Add(_name.With(l => l.Margin = new Padding(0, S(8), 0, 0)), stretch: false);
        card.Add(_path, stretch: false);
        var buttons = Ui.Row(S(8));
        var choose = new ModernButton("Choose template…", ButtonVariant.Primary, Icons.FolderOpen);
        var export = new ModernButton("Save a copy to edit…", ButtonVariant.Secondary, Icons.Save);
        choose.Click += (_, _) => Choose();
        export.Click += (_, _) => Export();
        _standard.Click += (_, _) => Use(null, []);
        buttons.Controls.AddRange([choose, export, _standard]);
        card.Add(buttons.With(b => b.Margin = new Padding(0, S(12), 0, S(8))), stretch: false);
        card.Add(_message, stretch: false);
        card.Add(Ui.Text("Save a copy of the standard template, change it in Word and choose it here. IntunePrepTool reads the template and never changes it. " +
            "Script code is not included and values that look like a password or license key are hidden.", Theme.Body, Theme.TextSecondary, S(760)), stretch: false);

        card.Add(Ui.Section("Fields").With(l => l.Margin = new Padding(0, S(18), 0, S(6))), stretch: false);
        void Fields(string title, IEnumerable<string> names)
        {
            card.Add(Ui.Text(title, Theme.BodyStrong, Theme.Text, S(760)).With(l => l.Margin = new Padding(0, S(8), 0, S(2))), stretch: false);
            card.Add(Ui.Text(string.Join("   ", names.Select(n => "{{" + n + "}}")), Theme.Mono, Theme.TextSecondary, S(760)), stretch: false);
        }
        Fields("Anywhere, also in the header and footer", PackageDocument.PackageFields);
        Fields("Per Win32 app, between a paragraph {{#Apps}} and a paragraph {{/Apps}}", PackageDocument.AppFields);
        Fields("Per action, also between those paragraphs. The table row or paragraph repeats itself",
            PackageDocument.Lists.SelectMany(l => PackageDocument.ItemFields.Select(f => $"{l}.{f}")));
        flow.Controls.Add(card);
        Controls.Add(flow);
        ShowCurrent();
    }

    public override string Title => "Templates";
    public override string Subtitle => "The Word template that Documentation uses to describe a package.";
    public override string? NavKey => "templates";

    private void ShowCurrent()
    {
        var path = _shell.Services.Settings.DocumentTemplate;
        _name.Text = path is null ? "Standard template" : Path.GetFileName(path);
        _path.Text = path ?? "Part of IntunePrepTool";
        _standard.Enabled = path is not null;
    }

    private void Use(string? path, IReadOnlyList<string> problems)
    {
        _shell.Services.Settings.DocumentTemplate = path;
        _shell.Services.Settings.Save();
        ShowCurrent();
        if (problems.Count > 0) _message.Show(StatusKind.Warning, "Template selected, but check these points", string.Join(Environment.NewLine, problems.Take(8)));
        else _message.Show(StatusKind.Success, path is null ? "The standard template is used" : "The template is ready to use", "Choose Documentation in the package editor.");
    }

    private void Choose()
    {
        using var picker = new OpenFileDialog { Title = "Choose template", Filter = "Word document or template (*.docx;*.dotx)|*.docx;*.dotx" };
        if (picker.ShowDialog(_shell.Window) != DialogResult.OK) return;
        try
        {
            var problems = WaitForm.Run(_shell.Window, "Checking the template", _ => WordTemplate.Check(WordTemplate.Read(picker.FileName)));
            Use(picker.FileName, problems);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _message.Show(StatusKind.Danger, "This file can't be used", ex.Message);
        }
    }

    private void Export()
    {
        using var picker = new SaveFileDialog { Title = "Save a copy to edit", Filter = "Word document (*.docx)|*.docx", FileName = "IntunePrepTool documentation template.docx" };
        if (picker.ShowDialog(_shell.Window) != DialogResult.OK) return;
        try
        {
            WaitForm.Run(_shell.Window, "Saving the template", _ => File.WriteAllBytes(picker.FileName, WordTemplate.Default()));
            _message.Show(StatusKind.Success, "Copy saved", "Change it in Word and select it with Choose template.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _message.Show(StatusKind.Danger, "The copy could not be saved", ex.Message);
        }
    }
}
