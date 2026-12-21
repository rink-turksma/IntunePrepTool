namespace IntunePrepTool.App.UI;

/// <summary>
/// Accessibility for owner-drawn controls: exposes them as buttons with a name and a default action,
/// so screen readers and UI Automation (and tools that drive the UI) can use them.
/// </summary>
internal sealed class PressableAccessibleObject : Control.ControlAccessibleObject
{
    private readonly Action _press;
    private readonly Func<string?> _name;
    private readonly AccessibleRole _role;

    public PressableAccessibleObject(Control owner, Action press, Func<string?> name, AccessibleRole role = AccessibleRole.PushButton)
        : base(owner)
    {
        _press = press;
        _name = name;
        _role = role;
    }

    public override AccessibleRole Role => _role;
    public override string? Name => _name() ?? base.Name;
    public override string? DefaultAction => "Press";

    public override void DoDefaultAction()
    {
        // Run after the accessibility call returns, so a dialog opened by the action does not block the caller.
        if (Owner is { Enabled: true, IsHandleCreated: true } owner)
            owner.BeginInvoke(_press);
    }
}
