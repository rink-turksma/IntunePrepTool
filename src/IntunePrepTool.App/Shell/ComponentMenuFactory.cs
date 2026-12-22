using IntunePrepTool.App.UI;
using IntunePrepTool.App.Views.Editors;
using IntunePrepTool.Core.Packaging;

namespace IntunePrepTool.App.Shell;

/// <summary>Builds the "Add component" menu (grouped by category, with icons; per context where needed).</summary>
internal static class ComponentMenuFactory
{
    public static ContextMenuStrip CreateMenu(PackageProject? project, Action<ComponentKind, AppTarget> onAdd)
    {
        var menu = new ContextMenuStrip
        {
            Renderer = Theme.CreateMenuRenderer(),
            Font = Theme.Body,
            ShowImageMargin = true,
            ImageScalingSize = new Size(S(16), S(16)),
            Padding = new Padding(S(4))
        };
        menu.Items.AddRange(Create(project, onAdd).ToArray());
        return menu;
    }

    public static IEnumerable<ToolStripItem> Create(PackageProject? project, Action<ComponentKind, AppTarget> onAdd)
    {
        if (project is null)
            yield break;

        ComponentCategory? lastCategory = null;
        foreach (var descriptor in ComponentCatalog.All)
        {
            if (lastCategory != descriptor.Category)
            {
                if (lastCategory is not null) yield return new ToolStripSeparator();
                yield return new ToolStripLabel(descriptor.Category.DisplayName().ToUpperInvariant())
                {
                    Font = Theme.CaptionStrong,
                    ForeColor = Theme.TextTertiary,
                    Padding = new Padding(0, S(4), 0, S(2))
                };
                lastCategory = descriptor.Category;
            }

            var targets = project.GetWin32Apps().Select(a => a.Target).Where(t => project.CanAdd(descriptor.Kind, t)).ToList();
            var item = new ToolStripMenuItem(ComponentEditorFactory.SelectionLabel(descriptor))
            {
                Enabled = targets.Count > 0,
                Image = Icons.ToBitmap(Icons.For(descriptor.Kind), targets.Count > 0 ? Theme.Accent : Theme.TextTertiary),
                Padding = new Padding(0, S(3), 0, S(3)),
                ToolTipText = targets.Count > 0
                    ? descriptor.Description
                    : descriptor.UnsupportedHint ?? "Not available in this package's context."
            };

            if (targets.Count == 1)
            {
                var target = targets[0];
                if (project.HasMultipleApps)
                    item.Text += $"   ({target.DisplayName(project.ShowArchitecture)})";
                item.Click += (_, _) => onAdd(descriptor.Kind, target);
            }
            else
            {
                foreach (var target in targets)
                {
                    var sub = new ToolStripMenuItem($"{project.AppName(target)}   ·   {target.DisplayName(project.ShowArchitecture)}")
                    {
                        Image = Icons.ToBitmap(Icons.For(target.Context), Theme.ContextColor(target.Context)),
                        ToolTipText = descriptor.HintFor(target.Context),
                        Padding = new Padding(0, S(3), 0, S(3))
                    };
                    sub.Click += (_, _) => onAdd(descriptor.Kind, target);
                    item.DropDownItems.Add(sub);
                }
            }

            yield return item;
        }
    }

    /// <summary>Component types for one Win32 app, grouped by category (structure "+" menu).</summary>
    public static IEnumerable<ToolStripItem> ForTarget(PackageProject project, AppTarget target, Action<ComponentKind, AppTarget> onAdd)
    {
        ComponentCategory? lastCategory = null;
        foreach (var descriptor in ComponentCatalog.All)
        {
            if (lastCategory != descriptor.Category)
            {
                if (lastCategory is not null) yield return new ToolStripSeparator();
                yield return new ToolStripLabel(descriptor.Category.DisplayName().ToUpperInvariant())
                {
                    Font = Theme.CaptionStrong, ForeColor = Theme.TextTertiary, Padding = new Padding(0, S(4), 0, S(2))
                };
                lastCategory = descriptor.Category;
            }
            var supported = project.CanAdd(descriptor.Kind, target);
            var item = new ToolStripMenuItem(ComponentEditorFactory.SelectionLabel(descriptor))
            {
                Enabled = supported,
                Image = Icons.ToBitmap(Icons.For(descriptor.Kind), supported ? Theme.Accent : Theme.TextTertiary),
                Padding = new Padding(0, S(3), 0, S(3)),
                ToolTipText = supported ? descriptor.HintFor(target.Context) : descriptor.UnsupportedHint
            };
            item.Click += (_, _) => onAdd(descriptor.Kind, target);
            yield return item;
        }
    }

    /// <summary>All four variants, including additional apps of an existing variant.</summary>
    public static IEnumerable<ToolStripMenuItem> AddAppItems(PackageProject project, Action<AppTarget> onAddApp)
    {
        foreach (var variant in PackageProject.AllVariants.Select(v => v.NextAvailable(project.Targets)))
        {
            var item = new ToolStripMenuItem($"{variant.Context.DisplayName()}  ·  {variant.Architecture.DisplayName()}{variant.Suffix}")
            {
                Image = Icons.ToBitmap(Icons.For(variant.Context), Theme.ContextColor(variant.Context)),
                Padding = new Padding(0, S(3), 0, S(3))
            };
            item.Click += (_, _) => onAddApp(variant);
            yield return item;
        }
    }
}
