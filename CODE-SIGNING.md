# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

**Status:** the release certificate has not been issued yet. Until then, preview builds are unsigned or signed with a test certificate that Windows does not trust.

## What is signed

`IntunePrepTool.exe` and the MSI installer of official releases. They are built from this repository by the workflow [release.yml](.github/workflows/release.yml) on GitHub-hosted runners. Files that are not on the [releases page](https://github.com/rink-turksma/IntunePrepTool/releases) are not official.

## Roles

| Role | Member |
|---|---|
| Author, reviewer and approver | [Rink Turksma](https://github.com/rink-turksma) |

Changes by others are reviewed before they are merged. The approver approves every signing request for a release by hand. Multi-factor authentication is used for GitHub and SignPath.

## Privacy

IntunePrepTool has no telemetry and sends no data to the author. It connects to other systems only for what you do in the app:

- Microsoft Entra ID, Microsoft Graph and Azure Storage: signing in, and creating and uploading apps in your own tenant.
- GitHub, PowerShell Gallery, Google Storage (libwebp), WinGet, Microsoft Store and Chocolatey: looking up versions and downloading tools or installers.
- At start it asks GitHub and the PowerShell Gallery for the newest versions. Turn this off under Prerequisites, "Check for newer versions when IntunePrepTool starts".

Settings, customers, tenants and logs stay on your PC. Uninstall through Windows Settings > Apps. Your settings in `%USERPROFILE%\.IntunePrepTool` stay until you delete that folder.

## Report a problem

Open an [issue](https://github.com/rink-turksma/IntunePrepTool/issues). Report misuse of the certificate to support@signpath.io.
