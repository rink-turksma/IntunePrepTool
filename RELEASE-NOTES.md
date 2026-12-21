# IntunePrepTool 2.0 preview

A complete rewrite of IntunePrepTool in C#. This is a preview: test it before you use it for production packages.

**New in 2.0**
- One package can produce several Win32 apps: System and User, 32-bit and 64-bit, with an install order and Intune dependencies.
- MSI, MSIX, EXE, WinGet, Chocolatey, PowerShell, scheduled tasks, files and folders, registry and shortcuts.
- Test install and uninstall from the app before you upload.
- Tenants sign in with a certificate. No client secret is stored.
- Upload with supersedence, dependencies, assignments and device filters.
- Unsaved work is recovered after a crash.
- Follows the Windows display scaling (100–200%).

**Installation**
- The MSI installs *IntunePrepTool Preview* next to version 1.x. Both keep working, each with its own settings.
- The portable zip needs no installation.
- .NET is included. Windows 10 or 11, 64-bit.
- Check the download with SHA256SUMS.txt.

**Not in 2.0**
- Packages from 1.x cannot be imported.
