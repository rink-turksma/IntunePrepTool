using IntunePrepTool.App.Commands;
using IntunePrepTool.App.Shell;
using IntunePrepTool.App.UI;

namespace IntunePrepTool.App.Views;

/// <summary>
/// Shown for features that are not built yet. Keeps every navigation item usable from day one
/// and documents what each screen is going to do.
/// </summary>
internal sealed class ComingSoonView : AppView
{
    private readonly AppCommand _command;

    public ComingSoonView(IShell shell, AppCommand command)
    {
        _command = command;

        var card = new Card { Dock = DockStyle.Top, Height = S(260), Padding = new Padding(S(32)) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, BackColor = Color.Transparent };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(96)));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var icon = new Panel { Size = new Size(S(72), S(72)), BackColor = Color.Transparent, Margin = Padding.Empty };
        icon.Paint += (_, e) => Icons.DrawInCircle(e.Graphics, Icons.Clock, new Rectangle(0, 0, S(71), S(71)), Theme.AccentSubtle, Theme.Accent, 20f);

        var text = Ui.Stack();
        text.Controls.Add(Ui.Text("Coming in a later step", Theme.SectionTitle));
        text.Controls.Add(Ui.Text(command.PlannedDescription ?? "This feature is planned for a later version.", Theme.Subtitle, Theme.TextSecondary, S(640)));
        text.Controls.Add(Ui.Caption("The navigation is already in place, so this page is replaced by the real feature without other changes.", S(640)));

        var buttons = Ui.Row();
        buttons.Margin = new Padding(0, S(16), 0, 0);
        if (shell.Services.Session.HasProject)
            buttons.Controls.Add(new ModernButton("Back to package editor", ButtonVariant.Primary, Icons.Package) { Margin = new Padding(0, 0, S(8), 0) }
                .With(b => b.Click += (_, _) => shell.Commands.Execute(AppCommandId.PackageEditor)));
        buttons.Controls.Add(new ModernButton("Home", ButtonVariant.Secondary, Icons.Home)
            .With(b => b.Click += (_, _) => shell.Commands.Execute(AppCommandId.Home)));
        text.Controls.Add(buttons);

        layout.Controls.Add(icon, 0, 0);
        layout.Controls.Add(text, 1, 0);
        card.Controls.Add(layout);
        Controls.Add(card);
    }

    public override string Title => _command.Text.Replace("&", string.Empty).TrimEnd('.');
    public override string Subtitle => "Not available yet";

    public override string? NavKey => _command.Id switch
    {
        AppCommandId.Customers => "customers",
        AppCommandId.Tenants => "tenants",
        AppCommandId.UploadToIntune or AppCommandId.UploadExistingIntunewin => "upload",
        AppCommandId.DownloadFromWinget or AppCommandId.DownloadFromMsStore => "download",
        AppCommandId.SearchWinget or AppCommandId.SearchChocolatey or AppCommandId.FindUninstallStrings
            or AppCommandId.OpenMsiWithOrca or AppCommandId.WingetRemediation => "tools",
        AppCommandId.GenerateScripts or AppCommandId.TestInstall or AppCommandId.TestUninstall
            or AppCommandId.CreateIntunewin or AppCommandId.OpenPackageFolder => "build",
        _ => null
    };
}
