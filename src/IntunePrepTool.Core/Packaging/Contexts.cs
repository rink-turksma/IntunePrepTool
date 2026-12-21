namespace IntunePrepTool.Core.Packaging;

/// <summary>The context a component (and the Win32 app it ends up in) is installed in.</summary>
public enum InstallContext
{
    /// <summary>Runs as SYSTEM, machine-wide (HKLM, Program Files, public desktop).</summary>
    System,

    /// <summary>Runs as the signed-in user (HKCU, %APPDATA%, user desktop).</summary>
    User
}

/// <summary>Which contexts a component type can be used in.</summary>
[Flags]
public enum ContextSupport
{
    None = 0,
    System = 1,
    User = 2,
    Both = System | User
}

/// <summary>
/// The context choice made at the start of the package wizard.
/// <see cref="SystemAndUser"/> produces two Win32 apps (two .intunewin files):
/// one installed as SYSTEM and one installed as the signed-in user.
/// </summary>
public enum PackageContextMode
{
    System,
    User,
    SystemAndUser
}

public static class ContextExtensions
{
    public static bool Includes(this PackageContextMode mode, InstallContext context) => mode switch
    {
        PackageContextMode.SystemAndUser => true,
        PackageContextMode.System => context == InstallContext.System,
        PackageContextMode.User => context == InstallContext.User,
        _ => false
    };

    public static IEnumerable<InstallContext> Contexts(this PackageContextMode mode)
    {
        if (mode.Includes(InstallContext.System)) yield return InstallContext.System;
        if (mode.Includes(InstallContext.User)) yield return InstallContext.User;
    }

    public static int AppCount(this PackageContextMode mode) => mode == PackageContextMode.SystemAndUser ? 2 : 1;

    public static bool Supports(this ContextSupport support, InstallContext context) => context switch
    {
        InstallContext.System => support.HasFlag(ContextSupport.System),
        InstallContext.User => support.HasFlag(ContextSupport.User),
        _ => false
    };

    public static string DisplayName(this PackageContextMode mode) => mode switch
    {
        PackageContextMode.System => "System context",
        PackageContextMode.User => "User context",
        PackageContextMode.SystemAndUser => "System + User context",
        _ => mode.ToString()
    };

    public static string DisplayName(this InstallContext context) => context switch
    {
        InstallContext.System => "System",
        InstallContext.User => "User",
        _ => context.ToString()
    };

    /// <summary>Intune "Install behavior" of the Win32 app for this context.</summary>
    public static string IntuneInstallBehavior(this InstallContext context) => context.DisplayName();
}
