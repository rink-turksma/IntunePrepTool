using IntunePrepTool.App.UI;
using IntunePrepTool.Core.Ai;

namespace IntunePrepTool.App.Views;

/// <summary>The library that is chosen in IntunePrepTool, and the names of the organizations. Read again for each refresh.</summary>
internal sealed record AiLibrarySource(Guid? LibraryId, IReadOnlyList<string> Organizations)
{
    public static AiLibrarySource ForThisPc() => new(Core.Configuration.AppSettings.Load().Library?.LibraryId,
        [.. new Core.Customers.JsonCustomerRepository().GetAll().Select(c => c.Name).Order(StringComparer.CurrentCultureIgnoreCase)]);
}

/// <summary>What one AI tool may do in the Package Library, and for which organizations. Hidden while there is no library.</summary>
internal sealed class AiLibraryChoice : FlowLayoutPanel
{
    private const string OnlyShared = "Shared packages only", Everything = "All organizations";
    internal readonly ModernComboBox Access = new() { Width = S(200), AccessibleName = "What this AI tool may do in the Package Library" };
    internal readonly ModernComboBox Scope = new() { Width = S(230), AccessibleName = "Organizations this AI tool may see in the Package Library" };
    private readonly ToolTip _tip = new();
    private Guid? _id;
    private bool _loading;

    /// <summary>The saved choice is for another library than the one that is used now.</summary>
    internal bool Outdated { get; private set; }

    public event Action? Changed;

    public AiLibraryChoice()
    {
        AutoSize = true;
        WrapContents = true;
        Margin = new Padding(0, S(4), 0, 0);
        Visible = false;
        Scope.Margin = new Padding(S(8), 0, 0, 0);
        Controls.AddRange([Access, Scope]);
        Access.Items.AddRange(["No library", "Search library", "Search and add to library"]);
        Access.SelectedIndex = 0;
        _tip.SetToolTip(Access, "Search shows packages, versions and which version your tenants have. Add copies a package with its files to the library. Rolling out to tenants is never possible for an AI tool.");
        _tip.SetToolTip(Scope, "Names of other organizations and their tenants are not shown to this AI tool.");
        Access.SelectedIndexChanged += (_, _) => Update(true);
        Scope.SelectedIndexChanged += (_, _) => Update(true);
    }

    private void Update(bool changed)
    {
        if (_loading) return;
        Scope.Visible = Access.SelectedIndex > 0;
        if (changed) Changed?.Invoke();
    }

    internal void Show(AiLibrarySource source, AiLibrary? saved)
    {
        _loading = true;
        _id = source.LibraryId;
        Outdated = saved is not null && saved.LibraryId != _id;
        var names = source.Organizations.ToList();
        // An organization that was removed here stays what it was until the user chooses.
        if (saved?.Organization is { } own && !names.Contains(own, StringComparer.OrdinalIgnoreCase)) names.Add(own);
        Scope.Items.Clear();
        Scope.Items.AddRange([OnlyShared, .. names.Select(n => new Organization(n)), Everything]);
        Scope.SelectedIndex = saved is null ? 0 : saved.Everything ? Scope.Items.Count - 1 : saved.Organization is { } name ? 1 + names.FindIndex(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) : 0;
        // Never carry a permission over to another library by itself.
        Access.SelectedIndex = saved is null || Outdated ? 0 : saved.Add ? 2 : 1;
        Visible = _id is not null;
        _loading = false;
        Update(false);
    }

    internal AiLibrary? Value => _id is not { } id || Access.SelectedIndex <= 0 ? null
        : new(id, Access.SelectedIndex == 2, (Scope.SelectedItem as Organization)?.Name, Scope.SelectedIndex == Scope.Items.Count - 1);

    private sealed record Organization(string Name)
    {
        public override string ToString() => "Shared and " + Name;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }
}
