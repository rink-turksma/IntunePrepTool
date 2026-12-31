# IntunePrepTool 2.0

Rewrite of [IntunePrepTool](https://github.com/rink-turksma/IntunePrepTool) in C# / .NET 10 (Windows Forms, custom modern UI).

The core idea of 2.0: **one IntunePrepTool package is composed of parts** and produces one Win32 app (**simple**)
or several (**multi**). Each Win32 app is System or User, 32-bit or 64-bit, with its own `.intunewin`.
You set the **install order and the Intune dependencies** between the apps in the package editor, also afterwards;
both are stored in the `.iptpkg` file for the upload.

## Package Library

Open **Settings → Library**. Choose **Local** or **Network share**, then browse or enter the folder path.

- For a new library, choose an existing empty folder and select **Create library**. The manifest `library.json` points to the first catalog, `catalog-0.json`. Both files share a library ID, schema version 1 and revision 0.
- For an existing library, select **Open library**. A network share accepts a UNC path or mapped network drive. Opening a folder never creates library files.
- **Saved library** shows the last successfully selected folder, its ID and connection status. **Check connection** verifies that the folder still holds the same library. If it has been replaced, review the new ID using **Open library** and select **Use replacement** only if you intend to switch.

Choose **Package Library** below **Home** to browse the saved location. Search across name, version, publisher and organization, combine the two filters or click a column heading to change the sort order. The table shows 25 entries per page. Versions come from the catalog. Device inventory is planned.

**Add a package to the library** with **Add existing package** in the Package Library, or **Add to library** in the package editor. Choose **Shared with all organizations** or **Only for** one organization from **Settings → Organizations / Customers**.

- The package, all its Win32 apps, actions, dependencies and source files are copied to `versions\<ID>` in the library with relative paths and a SHA-256 list (`version.json`). Your own package does not change.
- Tenant app IDs and assignments are copied with the package.
- Every version has the `.intunewin` and detection script of each Win32 app, in `versions\<ID>\intunewin\<app>`. The last build goes along when it still belongs to the package and its sources. Otherwise a new one is made, which needs the Win32 Content Prep Tool. A version takes about twice the space of its installers.
- Every version also has Word documentation, in `versions\<ID>\documentation`, made with your template from **Settings → Templates**. **Document** opens it. It is for people and not part of the version, so you can complete it. When your template cannot be read, the standard one is used and a message says so.
- A version that was added with Preview63 or older shows **No .intunewin in this version yet**. Choose **Create .intunewin** to make it, with the documentation, from the files in the library. When only the documentation is missing, the button is **Create documentation**. **Folder** opens the files of a version. Except for the documentation, only look or copy there: another changed file makes the version unusable.
- The package must be complete. Missing files are listed, and nothing is added.
- **Add as** suggests where the package belongs: a new package, a new version of an entry, or a variant of a shared package for one organization. Packages with the same name are linked automatically.
- A version in the library never changes. A changed package needs its own version number, such as `3.2-r1`.

Select a package to see its versions, and its variants or the shared package it belongs to. **New version…** checks the files of the selected version, copies it to a normal package folder and opens it in the editor. Add it to the library when it is ready.

**Remove from library…** removes the selected version, or the package with all its versions and the groups that were chosen for it. It asks first, and names the tenants that still have it according to the last reading. Files in the library are deleted and cannot be brought back. Your own package files stay, and nothing changes in Intune. IntunePrepTool still knows the apps in Intune that belonged to a removed version, so a next version can take over their groups. AI clients cannot remove anything.

**A library on a network share has one editor at a time**, for all users, windows and PCs. Choose **Edit library** to start and **Release** when you are done. Closing IntunePrepTool also releases it. Others can still read the library and see who is editing, on which PC and when that session was last seen. If the share stops responding, saving pauses until the connection is back. After a crash, only the same Windows user on the same PC can continue. Everyone who edits needs write access to the share.

**Take over…** is for an emergency, for example when a PC with an open session has crashed. It shows who is editing and what that session is doing, and asks for a reason and a confirmation. The other session can no longer save. Each takeover is recorded in a file in the folder `takeovers` of the library. To limit who may take over, create that folder and give only administrators write access to it.

**Settings → Tenant zones** groups the tenants that will get packages together, such as `Test tenant`, `Update zone A` and `Update zone B`. Add, rename and order zones, and choose one organization and one or more zones for each tenant. In each zone a tenant has its own Test and Production groups, so it can get an update in steps. When a tenant leaves a zone, its groups for that zone are removed from the library, after a question. Tenants are recognized by their tenant ID, so names can differ between PCs. Zones are saved in the library, each change at once. They do not change anything in Intune.

**Targets & groups…** sets who gets a package in each tenant, separately for Test and Production. A tenant in more than one zone has a line for each zone, with its own choice. Use Entra groups, all devices or all users, include or exclude, with the same settings as an upload. When apps in a package depend on each other, only the last app gets the groups. Intune installs the others first, as dependencies, so they need no assignment. The window shows which app is which. Apps without a dependency all get the groups, and one app can have its own. A destination is blocked when a group or device filter no longer exists in the tenant, or when the same group is used twice for one package: in both Test and Production, or in two zones of the tenant. **Check groups** asks the tenant again. Searching needs the tenant on this PC; other PCs can see what was chosen. If an organization has its own variant, its tenants do not get the shared package. This only saves a plan in the library: Intune is read, not changed.

**Versions in tenants…** shows which version of a package your Test and Production groups have in Intune. **Read all tenants** reads the apps and their assignments and changes nothing. A single version is shown only when every chosen group has it. Otherwise it shows `(partly)`, `Mixed` or `Not assigned`, and `Unknown` when there is no proof. The time of reading is always shown. Apps are found through the Intune app IDs in the package files. Someone who edits the library also saves the readings for others. Versions on devices are not read, because that needs an extra permission.

**Promote…** proposes how to give one version to a zone. The new version supersedes older versions in Intune, and older versions lose their assignment for the same groups. Under **Older version** you choose whether Intune uninstalls the old version first or the new one installs over it. Uninstall first is the default. An old version whose detection accepts "or newer" is always installed over: Intune would still see it after the update, and could then remove the new version. The proposal says so. When an older version had an app that the new one does not have, for example 32-bit instead of 64-bit, that app loses the groups as well. It is superseded when the new version has an app for the same place (System or User). Otherwise it stays on devices that have it, and the proposal says so. A dependency is not superseded, because Intune ignores that for an app without an assignment: its new version installs over the old one. Groups of other zones keep the version that they have. Choose the version, the zone, and Test or Production, then **Review**. For each tenant it reads Intune again and shows the steps: a new app when this version is not there yet, which older versions are superseded, which assignments are added or changed, and which ones an older version loses. An app with this version is used again. A tenant is blocked when something is unclear: a missing group or permission, an incomplete list, a policy set, or people who would certainly get two versions through **All devices** or **All users**. A review saves nothing and changes nothing in Intune.

**Roll out…** carries out the proposal for the selected tenant, after you confirm that tenant. When a new app is needed it uploads the .intunewin and detection script of this library version, after checking that they were not changed. A version without them gets a new .intunewin from its own files. It reads the tenant again, and stops when anything is different from what you saw. Supersedence comes first, then the new version gets its groups. Only when Intune confirms that, the older version loses them. Settings from Intune and policy sets stay. Afterwards the tenant is read again: **Rolled out** means that Intune has everything of the proposal. After an error or **Cancel**, the window shows what is left, and a next rollout does only that. Each rollout is recorded in the folder `operations` of the library. **History** at a package shows who rolled out which version where, with the result and every step. AI clients cannot promote or roll out.

**Refresh** checks the saved library ID and updates the local index. If a network share is unavailable, **Offline · Read-only** shows the last synchronized data and timestamp when available. Access denied or a different library ID blocks cached results until a successful check. Use **Library settings** to review or change the location.

Opening or checking a library updates a separate SQLite index for each Windows user and library under `%LOCALAPPDATA%\IntunePrepTool\Library\<LibraryId>\index.db`. **Saved library** shows the last successful update. The catalog is authoritative. **Check connection** can rebuild a missing or damaged index from the active catalog without opening package files. The index stores IDs and optional name, version, publisher and organization fields.

**Settings → Organizations / Customers** has one folder per customer, and a fixed entry **All organizations**. That is the default, for packages that go to more than one tenant or customer. Devices do not get the name of a customer, and the library shares these packages with everyone. It has its own log folders and optional folder and tenant. New customers start with its log folders. **Use for new packages** makes it the active choice.

### Back up, move and repair a library

- **Back up** the whole folder of the library. Do it while nobody is editing: choose **Release** first. Everything is in it, except the packages in your own package folder.
- **Move:** copy the whole folder, then choose the new place in **Settings → Library** with **Open library** on every PC. Remove or rename the old folder. A copy has the same ID, so two copies that both stay in use would drift apart without a warning.
- **The PC of the editor crashed:** choose **Edit library** on that same PC and with the same Windows account. On another PC, use **Take over…** after you checked that nobody is working in it. Whatever was not finished is not in the library, and what is left of it is removed the next time a package is added.
- **`library.json` is damaged or missing:** the content is still there. Make a copy of the folder first. Find the `catalog-<number>.json` with the highest number, and write a new `library.json` with the `libraryId` and `revision` from that catalog:

  ```json
  { "schemaVersion": 2, "libraryId": "<libraryId>", "revision": <number>, "catalog": "catalog-<number>.json" }
  ```

- **The newest catalog is damaged:** the library keeps the last ten. Copy the newest good one to a number that was not used yet, for example `catalog-41.json` to `catalog-43.json` when 42 is damaged. Change `"revision"` in the copy to that number too, and point `library.json` to it. With an old number, PCs that have seen a later one refuse the library. A version that was added after the good catalog is no longer in the list, and its folder is removed the next time a package is added. Keep a copy of that folder when you need it.
- **A version says that a file was changed or is missing:** put back that file from a backup. `version.json` has the hash of every file. Or add the package again with its own version number.
- **A rollout was interrupted:** open **Promote…** and choose **Review**. It reads what Intune has now and only proposes what is left. The folder `operations` shows who started what and when. `Started` without an end means that it was interrupted.

Loading times, measured on a local disk: with 300 packages, 1,200 versions and 20 tenants opening takes about 0.03 seconds and saving 0.1. With 1,000 packages, 6,000 versions, 60 tenants and 30,000 readings that is 0.3 and 1 second, and every PC reads 28 MB to open it. On a slow connection the size counts most.

## Run

Requirements: Windows 10/11, .NET 10 SDK (or Visual Studio 2026).

```powershell
dotnet run --project src\IntunePrepTool.App
dotnet test
dotnet run --project tests\IntunePrepTool.EditorSmoke
```

On first start IntunePrepTool opens **Prerequisites**: one click installs everything that is required.

## Use IntunePrepTool from an AI client

The Claude app, Claude Code, OpenAI Codex and GitHub Copilot can work with your packages through a local [Model Context Protocol](https://modelcontextprotocol.io) server. The server is part of `IntunePrepTool.exe` (option `--mcp`): the client starts it in the background, it opens no window and listens on no port, unless you start the server for another AI tool yourself. What it answers is sent to the model of your client.

### Settings → AI: skills & MCP

1. Open **Settings → AI: skills & MCP**. Choose a client and a dedicated folder with saved packages on a local drive. Each client can have its own folder.
2. **Include skill** adds short instructions for the AI. Choose what the client may do: **Create, build and test** lets this client also make packages, build them and test them in Windows Sandbox. **Also ask for uploads** adds a request for an upload, which you approve in IntunePrepTool. **Read only** is the default.
3. **Connect** adds an entry named `intunepreptool` to the client's settings. Use **Update** after a change. Portable versions keep a copy in `%LOCALAPPDATA%\IntunePrepTool\Server`. Open a new version once and restart the client. An installed IntunePrepTool is used in place.
4. **Test server** checks the saved registration and compares the tools reported by the local server with the saved permission level. Save changes with **Update** first. The check opens no package and does not start the AI client.
5. Restart the client and choose **Example prompts** on its card. Select an action and, if needed, a package. Use **Copy prompt** and paste the text into that client. Copying does not run the action. If Codex does not see the tools the first time, start a new conversation.

**Example prompts** has one short prompt for each tool that the client may use, from creating a package to assigning the app. Choose from up to 20 recent packages in the saved folder, including subfolders, and replace the text in [brackets]. **Manual / other client** shows all prompts. Use **Update** to save changed settings or **Refresh** to reload the list.

**Manual setup** is an alternative to **Connect**. On the client's card, choose a package folder and access level, then select **Manual setup → Show settings**. For Codex, enter the command and individual arguments in the STDIO form or use **Copy TOML** for the configuration file. For Claude app, Claude Code and GitHub Copilot CLI, use **Copy JSON**. The app shows the target file. Preserve existing settings and merge only the new entry under `mcpServers`. Avoid duplicate registrations. Restart the client and ask it to use `ipt_info`.

**Remove MCP** disconnects one client after **Confirm removal**. The confirmation explains whether the optional skill is still shared or will be removed. Packages stay in place. Restart that client to close the connection. For a manual or edited registration, remove only `intunepreptool` in the client's own settings.

**Claude app or Claude Code?** They keep separate settings. Choose **Claude app** for the Windows app (chat, Cowork and local Code sessions) and **Claude Code** for the command line. For the app:

1. Choose **Connect** on the card **Claude app**.
2. Quit Claude with its icon near the clock and start it again. Closing the window is not enough. The server is then listed under **Settings → Desktop app → Extensions → Manage → Local MCP servers**.
3. Choose **Save skill…** and add the file in Claude: **Plugins → Add → Upload plugin**. The app takes skills from your account, not from a folder on your PC.

**GitHub Copilot and OpenAI Codex** can discover the same optional skill. Each needs its own MCP registration. A visible skill provides instructions only. If the Codex card says **Not connected**, choose **Connect** even if you already see the skill. The [Codex MCP settings](https://developers.openai.com/codex/mcp/) also support manual setup through **Settings → MCP servers → Add server**. Use one registration method to avoid duplicate entries.

**Word documentation** requires **Create, build and test** or **Also ask for uploads**. Upload access is optional. Ask your client to “Create the Word documentation for Demo.iptpkg using my configured template.” The tool `ipt_document` saves the document beside the package. Request documentation again after an upload to include the latest Intune app IDs.

**Another AI tool:** use the card **Other AI tool**. Choose a folder and what the tool may do.

- **Copy settings** gives the command as JSON, for a tool that starts MCP servers itself. Some tools use `servers` instead of `mcpServers`.
- **Start server** is for a tool that only takes an address. The server runs in IntunePrepTool at `http://localhost:47853/mcp` until you stop it or close the program. It answers only programs on this PC that send the key, and refuses web pages. **Copy address and key** gives both as JSON: treat the key as a password. **New key** locks out tools with the old one.
- **Save skill…** saves the instructions as a zip with the skill folder, or only `SKILL.md`.

An example with **Create, build and test**: *Update Demo with Demo-2.msi and test it in Windows Sandbox.*

| Tool | What it does | Needs permission |
|---|---|---|
| `ipt_info` | Version, available tools and the names of the packages in the folder | |
| `ipt_inspect` | Summary of a package: name, version, customer, apps, action types and what is missing | |
| `ipt_validate` | Whether it can be built, with a fix per issue, and whether the last build is current | |
| `ipt_create` | New package from an MSI, EXE, MSIX/Appx or PowerShell script (file or code), with the defaults of the wizard | yes |
| `ipt_exe_uninstall` | Installs an EXE in a new Windows Sandbox and saves how it is uninstalled and detected, or saves a command that you give | yes |
| `ipt_update` | New version next to the old one, optionally with a new installer or script. The original does not change | yes |
| `ipt_build` | Scripts and .intunewin | yes |
| `ipt_test` | Detection, install, detection, uninstall, detection in a new Windows Sandbox | yes |
| `ipt_capture` | Installs the package in a new Windows Sandbox, where you set up the app. Say in the chat when you are done, choose the changes, and they go into the package or into a settings package of their own | yes |
| `ipt_document` | The Word documentation, with your own template from **Settings → Templates** or the standard one. Never replaces an earlier document | yes |
| `ipt_status` | Progress or result of a build or test, or cancel it | yes |
| `ipt_plan_upload` | What an upload would do: tenant, new or update, and what blocks it. No sign-in | uploads |
| `ipt_publish` | Opens the upload window of IntunePrepTool, filled in. You decide there | uploads |
| `ipt_change_assignments` | Opens a window with the differences between the asked assignments and those in Intune, for an app that the package uploaded. You save there | uploads |
| `ipt_library_list` | Search the Package Library: name, version, publisher, organization | library |
| `ipt_library_status` | Versions of a package, and which version is assigned to Test and Production per tenant, as last read in **Versions in tenants…** Does not contact Intune | library |
| `ipt_library_add` | Adds a saved package with its files, .intunewin and detection script to the library, as a new package, version or variant | library, and yes |
| `ipt_library_import` | From one installer to the library in one step: makes the package or a new version, builds it and adds it. Asks for what is missing | library, and yes |
| `ipt_library_import_folder` | The same for every installer in a folder, optionally with subfolders. `preview` only shows what would happen | library, and yes |

- **EXE:** Inno Setup, NSIS and WiX Burn are recognized and get their usual silent arguments; a WinGet manifest next to the file is used when it is there. For other installers the client has to give the arguments. **MSIX** becomes a 64-bit System app unless you ask for a User app. **PowerShell** can be a `.ps1` or code from the client; the upload window tells you when a request contains script code.
- Paths are relative to the chosen folder. Links, other drives and parent folders are refused. An MSI can also be in the Downloads folder of the customer.
- Files outside those folders never go into a build that a client starts. Use **Create package directory** in the editor for such a package.
- Answers hold names, versions, relative paths and short messages. Scripts, arguments, registry values, notes and output of installers stay on your PC. The full output of a test is in `test-log.txt` next to the build.
- Existing packages and versions are never overwritten. Nothing is installed on your PC itself.
- Starting `ipt_test` invalidates previous passes for the selected builds. If the test stops or times out, run it again. Before saving results, IntunePrepTool rechecks the saved package, original inputs, generated Sandbox folders and build outputs for all selected apps. If it detects a change, it discards the results and keeps the local logs. Check the files, run `ipt_build`, then run `ipt_test` again. The AI upload window checks for a current passing result again when you choose **Upload**.
- The package and detection script are checked by content. For other files the check uses paths, sizes and modification times to avoid reading large installers again. Keep the generated source folder unchanged between building and testing.
- **Also ask for uploads** is a separate level. Only a build that passed in Windows Sandbox can be offered. The tenant and apps are fixed, assignments saved in the package are not used until you open them, and nothing is sent before you choose Upload in the window. The client gets the outcome and the app ID, never a token. For assignments the client gives group names; IntunePrepTool looks them up, and assignments that are not mentioned stay as they are, with all their settings.
- **Package Library:** a separate choice per client, off by default and only shown when a library is chosen in **Settings → Library**. Choose **Search library** or **Search and add to library**, and which organizations the client may see. It does not get the names of other organizations and their tenants. The permission is for that one library: after you switch to another library, the client loses access until you choose again. Adding uses the same steps as the editor, with one editor at a time. A client never takes over from someone else, never changes a version, and cannot choose groups or roll out. If it is not clear for whom a package is, the client has to ask you.
- **One prompt from an installer to the library:** *IntunePrepTool: package Inbox\Editor.msi and add it to the library.* When the library has a package with the same name, the newest version is the base, so its actions and settings stay. A name that only differs in version number or architecture is a question, not a second package. The same installer is never added twice, also when the client repeats the call; the same version with another installer is refused. For an EXE the client has to find out the silent arguments and the uninstall command first, and then continues with the same package. The import installs, tests and uploads nothing. The package stays in the package folder with the same `.intunewin` as in the library, so you can still test it.
- **A folder of installers:** *IntunePrepTool: add all installers in Inbox\December to the library.* The answer has counts and only lists what needs attention: a question, a file that cannot be read, or scripts, `.mst` and `.msp` files that were not used. Each finished package is saved at once. After Cancel, an error or closing the client, repeat the same prompt: it skips what is in the library and goes on with the rest. An MSI with `.cab` files next to it has to be imported on its own. One call takes at most 200 installers for one destination, from a folder below the package folder.
- Codex, Claude Code and Copilot CLI ask you before a tool that changes something, unless you turn that off in the client.
- Limits: 8 MiB per package file, 64 apps and 1,024 actions. A summary shows up to 12 apps, 16 actions per app and 16 issues, and says when it is shortened.

CLI detection checks local executable paths and can miss desktop installations. Only the default user profile of a client is supported.

| Client | Configuration relative to the user profile | Optional skill |
|---|---|---|
| [Claude app](https://support.claude.com/en/articles/10949351) | `claude_desktop_config.json` in `AppData/Local/Claude-Data/claude_*`. Older versions of the app: `AppData/Local/Packages/Claude_*/LocalCache/Roaming/Claude` or `AppData/Roaming/Claude` | From your account, see above |
| [Claude Code](https://code.claude.com/docs/en/mcp) | `.claude.json` | [`.claude/skills/intunepreptool/SKILL.md`](https://code.claude.com/docs/en/skills) |
| [OpenAI Codex](https://developers.openai.com/codex/mcp/) | `.codex/config.toml` | [`.agents/skills/intunepreptool/SKILL.md`](https://developers.openai.com/codex/skills/) |
| [GitHub Copilot](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers) | `.copilot/mcp-config.json` | [`.agents/skills/intunepreptool/SKILL.md`](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-skills) |

Codex and Copilot CLI can both discover the shared skill, even if only one requested it. Their MCP server settings remain independent. The last removal retains any edited skill. Existing third-party registrations and manually edited server entries block replacement. Local ownership records in `.IntunePrepTool/2.0/ai-registrations.json` contain hashes and installation flags. The manager keeps rollback data in memory during each change.

Run `dotnet test tests/IntunePrepTool.Core.Tests --filter FullyQualifiedName~AiProfileTests` for lifecycle tests. The MCP tests also start the server using the saved command and arguments from each generated profile. The **AI clients** workflow starts the real Claude Code, Codex and Copilot CLI on Windows with a temporary profile and a scripted model, without an account. To run it yourself, install the three npm packages in a folder and set `IPT_AI_CLIENTS` to that folder before `dotnet test tests\IntunePrepTool.Mcp.Tests`. VS Code integration is still pending.

Run the Windows UI check with isolated profiles after building the desktop project.

```powershell
dotnet run --project tests\IntunePrepTool.EditorSmoke -c Release -- --ai-skills src\IntunePrepTool.App\bin\Release\net10.0-windows
```

## Releases

1. Raise `BuildNumber` in `Directory.Build.props`, the only place for the version.
2. Run `build\release.ps1` on Windows. It checks packages, build, tests and screens, and creates an MSI, a portable zip and checksums in `artifacts\release\<version>`. Nothing is published.
3. Run `build\test-install.ps1 -Msi <file>` as administrator on a test machine or in Windows Sandbox.

A **preview** installs next to version 1.x. A **stable** release (`-Channel stable`) replaces 1.x and any preview, and comes with a WinGet manifest. `-SelfSigned` signs a test build with your own certificate (create it once with `build\new-test-certificate.ps1`). The GitHub workflow *Release build* does the same on a clean machine; a tag such as `v2.0.0-preview.35` creates a draft release.

At start the app looks for a newer release on GitHub and shows it on Home. It does not download or install anything.

## Prerequisites screen

| Item | Level | Source of "latest version" | Installed to |
|---|---|---|---|
| Win32 Content Prep Tool (IntuneWinAppUtil.exe) | Required | GitHub releases | `%LOCALAPPDATA%\IntunePrepTool\Tools` (no admin) |
| IntuneWin32App + MSAL.PS | Required | PowerShell Gallery | PowerShell modules (All users / Current user) |
| Microsoft.Graph.Authentication / Applications / Identity.SignIns | Recommended | PowerShell Gallery | always installed at **one aligned version** |
| Microsoft.WinGet.Client, Winget | Recommended | PowerShell Gallery / GitHub | `Repair-WinGetPackageManager -Latest` |
| Chocolatey, Orca, libwebp | Optional | Chocolatey feed / — / webmproject.org | |
| Windows Sandbox | Optional | Windows feature, compatibility check | `Enable-WindowsOptionalFeature` |

- Checks run in parallel at startup and always compare with the newest version online (no pinned versions like 1.x).
- **Install & update** combines all admin work into **one UAC prompt**; output is shown live.
- IntunePrepTool always imports the **highest installed** module version (`ModuleImports`), so old versions from 1.x don't interfere.
- Module scope (All users / Current user) and "check at startup" are options on the same screen.

## Structure

```
src/IntunePrepTool.Core        No UI. Domain model and rules (testable).
  Packaging/                   Contexts, Architecture (AppTarget = context + bitness), ComponentCatalog,
                               components, PackageProject (Apps: order, names, dependencies), Win32AppDefinition
  Wizard/                      PackageWizardState: all wizard rules, BuildProject()
  Prerequisites/               Checks, version sources (PSGallery, GitHub, feeds), install plan, PowerShell runner
  Persistence/                 .iptpkg (JSON) save/load
  Configuration/               Settings in %USERPROFILE%\.IntunePrepTool\2.0\
  Customers/                   Customer model, folders, 1.x customer list import
  Updates/                     Looks for a newer IntunePrepTool on GitHub
  Tenants/                     Tenant model, certificates, Graph provisioning (app registration + consent), connection test
  Building/                    MSI and PowerShell generation, editable sources and local test runner
  Sandbox/                     Windows Sandbox: session, agent script, test steps, capture and checked results

src/IntunePrepTool.Mcp         Local MCP server; compiled into IntunePrepTool.exe
tests/IntunePrepTool.Mcp.Tests MCP client and protocol tests

src/IntunePrepTool.App         Windows Forms UI
  Shell/                       MainForm, NavigationPane, StatusBar, PackageController (open/save), AppSession
  Commands/                    AppCommandId + CommandRegistry: every navigation item / button is a command
  Views/                       Home, Package editor, Prerequisites, Hub pages, Coming soon, Editors/
  Wizard/                      New package wizard: Context -> Components -> Details -> Summary
  UI/                          Theme (design tokens), Icons (Segoe Fluent Icons), modern controls, layout helpers,
                               Dpi (display scaling) and WidthFitter (narrow windows)

tests/IntunePrepTool.Core.Tests
```

## Display scaling

The app follows the Windows scaling of the main display (100–200%). Fonts are in points; every pixel size in the code is wrapped in `S(...)` from `UI/Dpi.cs`. Write `new Padding(S(20))`, not `new Padding(20)`. Lines of 1 pixel stay 1. New dialogs inherit from `DialogForm`, which keeps them inside the screen. Sign out and back in after you change the scaling in Windows.

## How new functionality plugs in

| To add... | Do this |
|---|---|
| A feature (e.g. Search Winget) | Create a view, then `Commands.Handle(AppCommandId.SearchWinget, ...)` in `MainForm.RegisterCommands`. Until then a "Coming soon" page is shown. |
| A detailed component editor | Add an `EditorBase` subclass and register it in `ComponentEditorFactory`. |
| Script generation for a component | Implement `IComponentScriptWriter` for that `ComponentKind` and register it in `ScriptGenerator`. |
| A new component type | Add a `ComponentKind`, a `PackageComponent` subclass, an entry in `ComponentCatalog` and a `[JsonDerivedType]`. Wizard and menus pick it up automatically. |
| A new prerequisite | Implement `IPrerequisite` (or add a `PowerShellModulePrerequisite`) in `PrerequisiteCatalog`. |

## Updating packages and choosing a logo

**Update existing package** opens an existing 2.0 .iptpkg, asks for a different version and creates a separate
folder with editable copies of the old sources. Cancel during copying to discard the temporary version and keep the form open for another attempt. Existing destinations and folders inside the old source are refused. Review the copied files,
replace the previous installers and verify the ProductCodes before rebuilding. This does not update Intune.

In **Package editor**, select the System or User app to set **Description (Company Portal)** for its own .intunewin. Older projects show their shared text until edited. Clear the field to use the Intune app name.

Under **Package details → Customer**, choose a JPG, JPEG, PNG or static WebP for the Company Portal.
WebP conversion uses dwebp from the libwebp prerequisite. The project embeds the PNG and each generated app
exports it as `output/logo.png` next to its source folder. Removing the logo does not change older snapshots.

## MSI workflow

Choose **New package → System or User → MSI**, finish the wizard and select the MSI action in the package editor.
For User use a compatible installer. The app supplies ALLUSERS=2 MSIINSTALLPERUSER=1, checks HKCU and uses the
customer's User log path. See [Microsoft's installation context guidance](https://learn.microsoft.com/en-us/windows/win32/msi/msiinstallperuser).
Browse for an MSI and optionally an MST or MSP. Review the ProductCode, especially when using a transform.
Detection uses the ProductCode by default. When upgrades reuse it, select **Require this version or newer for detection**.
The installed DisplayVersion must then be numeric and at least the MSI product version. Both registry views are checked.
The installer fields take extra arguments only. The generator provides the executable, operation, paths and log switches.
Long install and uninstall parameters wrap in both editors. Explicit line breaks become spaces. Quotes are preserved.

**Create package directory** saves the project and copies the selected MSI, MST and MSP into
`<project>.sources/<context>/source`. **Open in Orca** opens the working copy in Orca.
**Open source directory** opens the editable directory. Add supporting files and
subfolders here. After selecting additional installers, repeat Create package directory for those actions.

**Downloaded files are unblocked.** Windows marks a downloaded file as coming from another computer (**Properties → Unblock**). IntunePrepTool removes that mark from every file that it copies to a package, a build or the library. The file itself and its digital signature do not change, and your original download stays as it is. Unblocking says nothing about whether a file is safe: use installers from a source you trust.
The editor uses the copied paths. A different file with the same name is never overwritten.
All files in this folder are included, even if a component is later removed. Review it before distribution.

The EXE and PowerShell editors offer the same directory buttons. Each Win32 app has its own source folder.
The optional action name at the top of the MSI, EXE and PowerShell editors overrides the automatic file name
or script number. Clear it to revert to automatic naming.

## PowerShell actions

Choose **PowerShell script** in the wizard or **Add component**. For Install and Uninstall separately,
use **Import .ps1…** to load an editable copy, or paste code. Leave one side empty to skip it.
Save the project to keep the code in its JSON file. Avoid embedding secrets. The original files stay untouched.
Each action runs in a separate non-interactive Windows PowerShell process. Use `$PSScriptRoot` to locate source files.
Return 0 for success or 3010 for success with a pending restart. Other nonzero codes stop the package.

**Generate scripts** creates a snapshot next to the saved project in `<project>.build/<timestamp>/<context>/source`.

File and folder imports, installer preparation and script generation run in the background. Longer operations show progress in the main window. **Cancel** stops copying and discards the staged files. A multi-file selection is added together after copying finishes. Existing source files are preserved on conflicts. If a previous process stopped abruptly and left a `.import-<guid>` directory, inspect it and move it outside the source before building again.

**Packages on a network share.** Opening and saving a package, building and importing work on a share. When the share does not answer, a small window with **Cancel** appears and the rest of the app keeps responding. A copy that loses its connection is tried three times. After **Cancel** or an error the incomplete copy or `.intunewin` is removed. If the share is gone at that moment, IntunePrepTool removes it before the next operation in the same location, as long as the app stays open.

**Large packages.** Intune accepts Win32 apps up to 30 GB. Packaging and uploading use temporary space on the drive with your `%TEMP%` folder: IntunePrepTool warns when that is tight before packaging, and stops before the upload when the content does not fit.

**When an upload fails halfway.** Azure Storage can refuse a new upload address (HTTP 403) for about 30 seconds, until it knows the access policy behind it. Small apps run into this most. IntunePrepTool keeps trying for up to 3 minutes and shows that in the log. If one app of a package still fails, the apps that are already in Intune get their supersedence, dependencies and assignments, and their IDs are saved. They are no longer selected, so **Upload** then sends only the rest. That also works after you close and reopen the package.

Choose one context at a time for a combined project. Each app has one install entry point, one uninstall entry
point in reverse action order, and one detection script. The action files in that folder belong to the package.
PowerShell detection checks a success marker per install action. It cannot verify the script's external effects.
An uninstall-only package has no installed state.

**Test install** and **Test uninstall** each stage a fresh snapshot from the current editor state.
In **Execution order**, select the main script, an MSI line or a separate PowerShell action.
Selecting a step only changes the preview. Run always executes the whole selected app.
The built-in window shows the generated script and live output. **Run** performs a real operation on this computer
through Windows PowerShell 5.1. System tests request local administrator rights and do not emulate the Intune
SYSTEM account. User tests run with the app's current Windows account and privileges.
Use a test machine. Closing the preview before Run leaves the snapshot on disk without executing it.

### Test in Windows Sandbox

Choose **Windows Sandbox** in the test window to keep your PC unchanged. IntunePrepTool starts a new Sandbox and runs
the steps of Intune: detection, install, detection, uninstall, detection. A System app runs as SYSTEM, a User app as the
Sandbox user. Smart App Control is turned off inside the Sandbox, because it can make every MSI take two minutes and block
unsigned installers; on a device where it is on, results can differ. **Test install** leaves the Sandbox open so that you can look around; **Test uninstall too** goes on from there.

For an EXE, **Test install** compares the installed apps before and after, also in the Sandbox, and suggests the uninstall
command. Paths in the profile of the test user become `%LOCALAPPDATA%`, `%APPDATA%` or `%USERPROFILE%`.

Windows Sandbox is an optional item on the Prerequisites page. The page checks the Windows edition, version, processor,
memory and virtualization, and installs it when the PC is suitable (Windows restarts once). Winget and Chocolatey are not
part of the Sandbox.

### Capture settings in Windows Sandbox

**Capture settings** in the package editor finds the settings of an app without touching your PC:

1. The Sandbox starts and the package installs by itself.
2. Open the app there, change the settings, close it and click **Show my changes**.
3. Clear what you don't want and click **Add to package**. The Sandbox closes by itself.

Settings of the computer go to the System app, settings of the user to the User app. When the package has no such app yet,
IntunePrepTool offers to add it. A file that a user already has is kept; choose **Replace files that users
already have** to overwrite it. Changes that Windows makes by itself are hidden, and values that contain the profile path of
the Sandbox are not selected.

The package is shared read-only with the Sandbox; only a separate result folder is writable. Everything that comes back is checked
before it is added. The session folder in `%LOCALAPPDATA%\IntunePrepTool\Sandbox` is removed afterwards.

## Simple and multi packages (32/64-bit, install order, dependencies)

A Win32 app has one of four **variants**: System 32-bit (default), System 64-bit, User 32-bit, User 64-bit.

- **New package → Simple:** one Win32 app (.intunewin); pick one variant. The app gets the package name.
- **New package → Multi** creates several Win32 apps in install order. Use **Add another** to repeat a variant.
  Each app has its own column in step 2. Use **Next apps** for more than four apps.
  Extra instances get a suffix such as **#2** and can be renamed independently.
- **Afterwards** (package editor): *Package details → Win32 apps* lists the apps in install order with up/down,
  remove and **Add Win32 app**; adding a second app turns a simple package into a multi package. Select an app in the
  structure to change its **variant** (components move along; Chocolatey cannot move to User), its name and the apps
  it **depends on** (only apps above it, so there are never cycles; moving an app removes dependencies that would point
  to a later app). A new User app depends on the System app of the same bitness when the package has one.
- **Package file** stores apps in install order with their keys, names, dependencies and source folders.
  Projects with numbered apps require schema 4. Each extra app has its own key such as `System-x64-2`,
  source and output folders, and an `appInstance` on its actions. Other projects retain schema 3.
  Schema 1/2 files are converted when loaded (schema 1 without a bitness becomes 64-bit).
- **Folders:** build snapshots and editable sources use `System x86`, `System x64`, `User x86`, `User x64`.
- **Bitness is enforced by the scripts.** Intune starts install commands in a 32-bit process by default.
  `install.ps1` and `uninstall.ps1` of a 64-bit app relaunch themselves in 64-bit Windows PowerShell (Sysnative);
  a 32-bit app relaunches in 32-bit Windows PowerShell (SysWOW64). The output starts with `Package bitness: ...`.
  A 32-bit app therefore writes to `HKLM\SOFTWARE\WOW6432Node` and `Program Files (x86)`, also on 64-bit Windows.
- **Intune commands per app** (shown in the app editor with a Copy button, `Win32AppDefinition.InstallCommand` /
  `UninstallCommand`). The Intune Management Extension is a 32-bit process, so the PowerShell path decides the bitness:
  - 64-bit: `%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1`
  - 32-bit: `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1`
  The bitness check in the scripts stays as a safety net.
- **Requirements for the upload:** 64-bit apps require x64 Windows; 32-bit apps may install on x86 and x64.
  For 32-bit apps the detection script must run as a 32-bit process (`Win32AppDefinition.RunDetectionAs32Bit`).

## Tenants (certificate authentication)

**Tenants → Add tenant** replaces the 1.x flow (which created a client secret with AddAppRegPlainText.exe).
Enter a name, optionally the tenant (domain or ID), the app registration name (default `IntunePrepTool`) and a privacy
URL, then **Sign in and create**. Sign in in the browser with a Global Administrator or Privileged Role Administrator
(admin consent is needed). IntunePrepTool then:

1. creates a self-signed RSA 2048 certificate (2 years) in **Cert:\CurrentUser\My** (private key not exportable unless you tick
   *Allow export*),
2. creates the app registration (single tenant) with that certificate as its **only credential**, no client secret,
3. creates the service principal and grants admin consent for **DeviceManagementApps.ReadWrite.All** and **Group.Read.All**
   (app role IDs are looked up by name in the tenant),
4. saves the tenant in `tenants.json` (thumbprint only, no secrets) and tests the connection (app-only token with the
   certificate, read Intune apps; retried for about a minute while the consent propagates).

On failure the certificate and the app registration are removed again. Per tenant you can **Test connection**, **Renew
certificate** (adds a new certificate and keeps the current one until it expires), **Export .pfx** / **Import .pfx**
(replace the certificate on this PC) and **Remove** (optionally deletes the local certificate; the app registration stays in
Entra ID). The admin sign-in uses MSAL.NET with the public client of *Microsoft Graph Command Line Tools* and is not cached.

**The same tenant on another PC:** choose **Export .pfx** on the first PC (the certificate must have been made with *Allow
export*). It also writes a `.tenant.json` with the tenant ID and client ID, without secrets. On the other PC choose
**Tenants → Add existing**, pick the .pfx and enter its password. IntunePrepTool imports the certificate, signs in with it
and reads one app from Intune. Nothing changes in Entra ID and no administrator is needed. If signing in fails, the
certificate is removed again and no tenant is added.

## Scheduled tasks

Add **Scheduled task** (Scripts and automation) to the System or User app and configure it in the package editor:

- **Action:** PowerShell code (pasted or imported from a .ps1, saved in the package) or an existing program with arguments.
- **Run as (System app):** SYSTEM with highest privileges, or *every signed-in user* (Users group, limited rights;
  one machine-wide task, as in 1.x). In the **User app** the task belongs to the installing user only and is named
  `<task name> (<user>)`, because task names are unique per device.
- **Triggers:** at logon, at startup (System + SYSTEM only, 0–30 s random delay), daily and weekly (time and days,
  device local time). **Options:** run once at the end of the installation, time limit (0 = none). The task also
  starts after a missed run and runs on battery.
- **Where:** System tasks live in Task Scheduler under `\IntunePrepTool\`; their code is copied to
  `%ProgramData%\IntunePrepTool\ScheduledTasks` with its own ACL (SYSTEM and Administrators full control, Users read and
  execute), so standard users cannot change a script that runs as SYSTEM. User tasks use `%LOCALAPPDATA%`.
- **Uninstall** removes the task and the script. **Detection** checks that the task exists.
- The task's Windows PowerShell matches the app bitness (32-bit apps use SysWOW64 on 64-bit Windows).

## EXE installers and process trees

Choose the setup file, enter its silent arguments and select **Test this EXE**. Running the test makes real
changes on the test PC. The helper records selected HKLM and HKCU uninstall values before and after the
test in `%LOCALAPPDATA%\IntunePrepTool\TestRuns`. Keep these local JSON files private.
Review the changed entry and choose **Use suggestion**. After closing the test window, check the selected
action's method, path or product code, parameters and **Effective uninstall command**. Save the project.
Verify the parameters before testing removal. A full build requires an uninstall method.

For applications already installed, use **Find uninstall strings** in the EXE editor or **Tools**.
Search by name, publisher, registry key or command. This lookup runs in memory. It also works without
an open package. Suggestions can only be applied to an EXE action in the matching System or User context.

Setup and uninstall programs often copy themselves to `%TEMP%`, start that copy and exit with 0 straight away
(NSIS and several Inno Setup / InstallShield variants). The generated EXE steps therefore wait for the **whole
process tree** (`Wait-IptProcessTree`): every process started by the EXE or its child processes, matched on parent
process ID and creation time. The step reports `Waiting for <name> (PID ...)` and continues when all have exited,
with a shared 60 minute limit. A timeout or failed process query stops the script. It does not terminate
the installer. Check the device before retrying. On completion the original EXE supplies the exit code.

## Build folders

**Source** next to **Generate scripts** opens the latest complete script snapshot. New test runs
have a `-test` suffix and are skipped. Edit original files using **Open source directory** in the
component editor. **Output** next to **Create .intunewin** opens the folders for the most recent
successful build recorded in the package. A folder containing just a logo is skipped. When the run
produced several apps, Explorer opens a folder for each app. The status bar reports missing results.
The same buttons are on **Build & test**. Build progress appears inside the application.

## Additional actions

- **File or folder** offers **Copy files…**, **Copy folder…**, **Create empty folder**, **Add removal** and **Capture files…**. Select a table row to edit its phase, source, destination, overwrite policy and cleanup. Imports go to the app's editable source folder. A folder copies its contents directly into the destination. Review the proposed destination before testing. Manual copies skip existing files by default. Overwrite replaces files without a backup.
- **Remove on uninstall** tracks newly created files and directories per action in `IntunePrepTool\FileActions` under ProgramData or LocalAppData. Each successful copy or folder creation is recorded as it completes, so a failed copy can be retried or uninstalled. Explicit uninstall rows run in editor order, followed by automatic cleanup in reverse order within the component. Cleanup checks each file against the installed copy. Modified, previously existing and unrelated files stay in place. Overwritten content is not restored. Only empty directories created by that action are removed. **Add removal** is an independent explicit delete of a file or empty folder. Removing an editor row leaves the source files in place.
- **Import .reg…** reads Windows Registry Editor 5.00 exports into editable rows without running the export. Choose install or uninstall. Use separate files for HKLM and HKCU. An incompatible hive, unsupported value or malformed entry rejects the import. Empty section headings do not create keys.
- **Registry** uses the app's registry view and hive. Add separate rows for installation and cleanup. Enter paths below the hive. DWord and QWord use unsigned decimal, Binary uses hex bytes and MultiString uses one line per entry. Detection checks type and data or absence as configured. Only empty keys can be removed.
- **Tools → Capture registry and files** compares either source or both together. Choose `HKCU\Software`, `HKLM\Software` or a narrower branch and the registry view. For files, browse to a folder or start with `%APPDATA%`, `%LOCALAPPDATA%` or `%ProgramData%` and append the vendor and application folders.
  1. Choose **Start capture** and wait for **Baseline ready**. Change settings in the application and save them.
  2. Click **Compare**. Check the added, changed and removed rows. Full Software scans and file scans start with nothing selected. **Select added / changed** leaves removals unchecked.
  3. Check both destinations. HKCU needs a User app, HKLM a System app with matching bitness. Profile files need a User app. Choose **Add to install** or **Add to uninstall** and save. Both apply the changes as shown. Changed files overwrite existing copies. A folder addition creates the folder and only selected files are copied. Deletion targets one file or an empty directory.
  4. Without a project, **Save report** exports selected differences as JSON. **Export .reg** exports checked registry values. **Save before** and **Save after** contain the full registry snapshots. Review private settings before sharing.
- **Capture limits** include skipped inaccessible entries, links, offline files and binary registry values above 128 KiB during a full Software scan. Use a smaller branch for large binary values. File comparison uses size and modification time plus a content hash up to 8 MiB. Registry capture compares values, so empty keys are omitted.
- **Registry** and **File or folder** also offer capture for the current action. Select a row to edit it below the table. Use the arrows to change order. **Delete row** removes the instruction from the project and leaves source files in place.
- **Shortcuts** creates .lnk files or HTTP(S) .url links. Enter the icon path as it will exist on the device. Uninstall checks the target and arguments of a .lnk or the content of a .url before removal. An identical pre-existing link also matches.
- **MSIX** reads the manifest of a selected .msix, .appx, .msixbundle or .appxbundle. Use **Reload metadata** for an existing action or a replaced file. Windows [derives the package family](https://learn.microsoft.com/en-us/windows/win32/api/appmodel/nf-appmodel-packagefamilynamefromid) from the identity. Add dependencies manually. Reading the manifest does not verify its signature.
  - Detection and the post-install check use the family and optional minimum version. Clear the minimum to accept any version. Reloading resets it to the suggested value. Bundles need a common application version for a suggestion. In System context it must also match the bundle version.
  - User acts on the current profile. System uses [provisioning](https://learn.microsoft.com/en-us/powershell/module/dism/add-appxprovisionedpackage?view=windowsserver2025-ps) with SkipLicense for eligible packages. Removal uses the family regardless of version. System removal [deprovisions](https://learn.microsoft.com/en-us/powershell/module/dism/remove-appxprovisionedpackage?view=windowsserver2025-ps) the app and leaves existing profiles in place.
- **WinGet** uses an exact ID, source and scope. Check agreement terms before running silent installation. See [install](https://learn.microsoft.com/en-us/windows/package-manager/winget/install) and [list](https://learn.microsoft.com/en-us/windows/package-manager/winget/list). **Chocolatey** installs through the CLI on the device. Both managers must be available to the installation account on the target device. Use a Scheduled task for automatic updates.
  - **Version:** leave it empty to install the latest version; detection then only checks that the app is there. With a version, detection also needs that version or a newer one, so an older one is updated. Tick **Detect any version** to accept an older one too.
  - WinGet does not always know the version of an app. When it says *Unknown*, the app counts as installed, because installing again would not change that.
  - Chocolatey detection reads the installed package from disk (`lib\<id>\<id>.nuspec`) and works with CLI 1.x and 2.x. An older version is upgraded to the version you chose, and a newer one is left alone.

## Catalogs and existing installers

**Tools** offers [WinGet search](https://learn.microsoft.com/en-us/windows/package-manager/winget/search) and [Chocolatey Community search](https://docs.chocolatey.org/en-us/choco/commands/search/). Copy an ID or use **Search catalog** in an editor to select an ID and optionally pin a version. The native clients must be installed. Client messages are available below the results.

**Download** uses [WinGet download](https://learn.microsoft.com/en-us/windows/package-manager/winget/download) with a new folder for each request. Select the destination or keep the current customer's Downloads folder. Store searches also accept apps.microsoft.com product URLs. Store downloads omit the offline licence. The client can return a source or licence error. No installer is run. Select downloaded files from the applicable component editor.

**WinGet remediation** exports detection.ps1 and remediate.ps1. These query [available upgrades](https://learn.microsoft.com/en-us/windows/package-manager/winget/list) for one exact ID before requesting a [silent upgrade](https://learn.microsoft.com/en-us/windows/package-manager/winget/upgrade). Use a device with WinGet configured to work unattended. Review both scripts before deployment.

**Upload existing .intunewin** accepts an archive and a separate PowerShell detection script. Check both commands, version and install context before opening the tenant review. Settings apply to this upload session only. The current project stays open.

New builds store a per-app freshness check. Before upload, the app checks component configuration, input paths, file sizes, modification times, archive metadata and detection script contents. If these changed, rebuild the affected app. This is not a full content comparison of the installers. Older builds are labelled as unchecked.

## Using a download, recovery and copying

- **Use a download:** after a WinGet or Store download, choose **New package…** or **Add to package…**. The name, version, publisher and silent parameters come from the WinGet manifest when it has them. Check them, and test an EXE to find its uninstall command. Zip archives and portable apps are not added.
- **Recovery:** while a package has unsaved changes, a draft is kept in `%USERPROFILE%\.IntunePrepTool\2.0\Drafts`. After a crash, the next start offers to recover it. A draft never overwrites a package file that changed in the meantime.
- **Copy a component:** use the copy button above the structure or Ctrl+D. With several apps, choose the target app. Source files of File or folder actions are copied to that app. Review paths and registry keys when you copy between System and User.
- **MSIX in the System app** needs a 64-bit app on 64-bit Windows; the editor warns when the app is 32-bit.

## Context rules

All ten listed actions have editors and script writers. Check the target device prerequisites before testing.

| Component | System | User | Notes |
|---|:-:|:-:|---|
| MSI | ✓ | ✓ | Requires a compatible MSI for per-user installation |
| MSIX | ✓ | ✓ | System = provisioned, User = Add-AppxPackage |
| EXE | ✓ | ✓ | |
| Winget | ✓ | ✓ | `--scope machine` / `--scope user` |
| Chocolatey | ✓ | | machine-wide |
| PowerShell script | ✓ | ✓ | |
| Registry | ✓ | ✓ | HKLM / HKCU |
| Shortcuts | ✓ | ✓ | incl. web links (replaces 1.x Weblink) |
| File or folder | ✓ | ✓ | |
| Scheduled task | ✓ | ✓ | "At startup" only in System |

## Detection

`detection.ps1` checks two things, in this order. The first check that fails is reported as `Not detected: …` with exit code 1, so you can see the reason when you run the script yourself.

1. **The package version.** After everything has succeeded, `install.ps1` writes the version to the registry, like version 1.x did: `SOFTWARE\Intune_<customer>\<app name>`, value `Version`. System apps use HKLM (32-bit apps below WOW6432Node), User apps HKCU. Without a customer the key is `SOFTWARE\IntunePrepTool\<app name>`. The uninstall script removes the key, unless another version has replaced it. The Win32 app page shows the exact key. There you also choose between exactly this version (default) and this version or newer.
2. **Every action of the app:** product code, package ID, registry value, file and so on.

Per **registry** action choose *Must have this result* (default), *Value must exist, data may differ* or *Don't check*. Per **file or folder** action choose *Must exist* (default), *Same content as in the package* (only with Overwrite existing files) or *Don't check*. Use a loose rule for settings that users change themselves: otherwise Intune installs the app again after every change.

Apps built before preview 43 keep their old detection in Intune. Create the .intunewin again and upload it to use this.

## Documentation in Word

**Documentation** in the package editor creates `<package> documentation.docx` next to the package file: package details and, per Win32 app, the settings, install, uninstall and detection actions, assignments and Intune app IDs. An existing document is never replaced. Nothing is built or uploaded.

Use your own layout with **Settings → Templates**: save a copy of the standard template, change it in Word and choose it (.docx or .dotx, no macros). The page lists all fields.
- `{{Package.Name}}` and the other `Package` and `Document` fields work everywhere, also in the header and footer.
- Everything between a paragraph `{{#Apps}}` and a paragraph `{{/Apps}}` repeats per Win32 app.
- A table row, or a paragraph outside a table, with a field such as `{{Install.Title}}` repeats per action.

Script code and full source paths are left out. Values of arguments and registry entries with names such as password, token or license key are shown as •••. Check the document before you share it: other names are not recognized.

## Build and upload (2.0)
- **Update existing package** keeps previous tenant IDs for supersedence and dependencies. Build each new version before uploading it.
- **Create .intunewin** (Build → 4) generates fresh scripts per Win32 app and runs IntuneWinAppUtil.exe. The output goes to `<package>.build\<time>\<app>\output\install.intunewin`; the path is stored in the package.
- **Upload to Intune** (Build → 5) uploads the built apps to a tenant (certificate sign-in) with Microsoft Graph. It sets dependencies between the apps in install order and, optionally, supersedence of one or more apps chosen from the tenant (update or replace per app). App IDs per tenant are stored in the package.
- **Update the existing app** (choice per app in the upload window, when an earlier upload is still in the tenant) sends the new content to the same Intune app instead of creating a new one. Version, commands, architecture and detection change together, after all content has been processed. Name, texts, logo, return codes, extra requirement rules, assignments and supersedence stay. If something fails before that, the app keeps its current content. The install behavior (System or User) has to be the same.
- **Change assignments** (Upload page) shows the current assignments of any Win32 app in a tenant and changes them without an upload. It lists the changes before saving. Settings that IntunePrepTool does not know stay as they are. If someone else changed the assignments in the meantime, nothing is saved.
- **Upload time** in the log covers one app, from reading the archive through setting the committed content version. Preparation includes local extraction, Graph registration and waiting for Azure storage. Transfer includes Azure's confirmation of the block list. Intune commit includes processing the file and selecting its version. Sign-in, package creation, relationships, assignments and subsequent publication checks are separate. During transfer, bytes sent can exceed bytes confirmed until Azure acknowledges each block.
- **Open package folder** opens the newest build folder.
- **Assignments** (Upload → Assignments…): Required, Available or Uninstall to Entra device or user groups (include or exclude), all devices or all users. Device targets can use an Intune device filter. **Schedule, restart, download…** sets the start time, the deadline (UTC or the time of the device), the restart grace period with countdown and snooze, and foreground download. Saved per tenant in the package and confirmed after the upload.
- **Tenant permissions:** DeviceManagementApps.ReadWrite.All, Group.Read.All and DeviceManagementConfiguration.Read.All (device filters). Existing tenants: Tenants → Update permissions.
