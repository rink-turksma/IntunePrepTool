extern alias desktop;

using System.Diagnostics;
using IntunePrepTool.Core.Ai;
using desktop::IntunePrepTool.App.Views;
using desktop::IntunePrepTool.App.UI;

internal static partial class Program
{
    private static void CheckAiSkills(string appDirectory, bool accessOnly)
    {
        var server = Path.Combine(appDirectory, "IntunePrepTool.exe");
        if (!AiServerProbe.Available(server)) throw new FileNotFoundException("Build the desktop app with its MCP server first.");
        var temp = Directory.CreateTempSubdirectory("ipt AI test ");
        // As in the running app: DoEvents would take the context of the UI thread away after every round.
        WindowsFormsSynchronizationContext.AutoInstall = false;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        try
        {
            var profile = temp.CreateSubdirectory("temporary profile").FullName;
            var packages = temp.CreateSubdirectory("Demo packages").FullName;
            var manager = new AiProfileManager(profile);
            var custom = false;
            var libraries = new AiLibrarySource(null, []);
            using var form = new Form { ShowInTaskbar = false, Opacity = 0, ClientSize = new Size(960, 820) };
            using var view = new AiSkillsView(profile, server,
                c => new(c == AiClient.CopilotCli ? null : "demo.exe", "1.0", custom && c == AiClient.Codex ? "CODEX_HOME" : null),
                _ => packages, () => libraries);
            form.Controls.Add(view);
            form.Show();
            using var refresh = (ModernButton)view.CreateHeaderActions().Single();
            var prompts = Descendants(view).OfType<AiPromptCard>().Single();
            void Ready()
            {
                var timer = Stopwatch.StartNew();
                while (!refresh.Enabled || prompts.Loading)
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(25)) throw new TimeoutException("Settings did not finish loading.");
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Application.DoEvents();
            }
            void Check(bool success, string message)
            {
                if (!success) throw new InvalidOperationException(message);
            }
            void Click(ModernButton button)
            {
                Check(button.Enabled && button.Visible, button.Text + " unavailable");
                button.PerformClick();
                Ready();
            }
            void Layout(int width, int height, string key)
            {
                form.ClientSize = new Size(width, height);
                Application.DoEvents();
                var stack = Descendants(view).OfType<ScrollStack>().Single();
                Check(!stack.HorizontalScroll.Visible,
                    $"Unexpected horizontal scrolling at {width}, viewport {stack.ClientSize}, content {stack.Controls[0].Size}");
                foreach (var card in Descendants(view).OfType<AiClientCard>())
                {
                    var row = card.Connect.Parent!.Controls.Cast<Control>().Where(c => c.Visible).ToArray();
                    Check(!row.Any(a => row.Any(b => a != b && a.Bounds.IntersectsWith(b.Bounds))), $"Controls overlap at {width}.");
                    foreach (string item in card.Access.Items)
                        Check(TextRenderer.MeasureText(item, card.Access.Font).Width < card.Access.Width - 30, $"No room for '{item}' in {card.Access.Width}");
                    foreach (var control in Descendants(card).Where(c => c.Visible && c is ModernButton or ModernCheckBox or ModernComboBox or Pill))
                    {
                        var bounds = card.RectangleToClient(control.RectangleToScreen(control.ClientRectangle));
                        Check(card.ClientRectangle.Contains(bounds), control.Text + " clipped at " + width);
                    }
                }
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output);
                    using var image = new Bitmap(width, height);
                    view.DrawToBitmap(image, new Rectangle(0, 0, width, height));
                    image.Save(Path.Combine(output, $"ai-{key}.png"));
                }
            }

            view.OnActivated();
            Ready();
            Check(view.Title == "AI: skills & MCP", "Wrong settings page title.");
            var cards = Descendants(view).OfType<AiClientCard>().ToDictionary(c => c.Client);
            Check(cards.Count == 4 && cards.Values.All(c => c.Root is null), "Expected four new profiles.");
            Check(cards.Values.All(c => c.Skill.Enabled), "Optional skill cannot be changed.");
            Check(!Directory.EnumerateFileSystemEntries(profile).Any(), "Viewing settings wrote to disk.");
            Layout(960, 820, "initial");
            var desktopApp = Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "Claude-Data", "claude_pzs8sxrjxfjjc")).FullName;
            Click(refresh);
            Check(Descendants(view).OfType<Label>().Any(l => l.Text == "IntunePrepTool: list my packages."), "Example without a package is missing.");
            var packageFile = Path.Combine(packages, "Real 1.0.iptpkg");
            File.WriteAllText(packageFile, "{}");
            foreach (var (client, card) in cards)
            {
                if (client == AiClient.CopilotCli)
                {
                    Check(!card.Test.Enabled && Descendants(card).OfType<Label>().Any(l => l.Visible && l.Text.Contains("Skill found.")),
                        "A shared skill alone must not look like a connection.");
                }
                Check(card.Remove.Visible && !card.Remove.Enabled, "An absent server cannot be removed.");
                Click(card.Manual);
                Click(card.Prepare);
                Check(card.Example.Visible && card.Example.Text.Contains("--package-root") &&
                    card.Example.Text.Contains(client == AiClient.Codex ? "[mcp_servers.intunepreptool]" : "mcpServers") &&
                    !card.Example.Text.Contains("--allow-") && manager.Inspect(client).Server == AiFileStatus.Absent,
                    "Manual setup must show only the selected settings, without registering anything.");
                if (client == AiClient.Codex)
                {
                    card.Access.SelectedIndex = (int)AiAccess.Build;
                    Check(!card.Example.Visible && card.Example.Text == "", "Stale configuration after changing access.");
                    Click(card.Prepare);
                    Check(card.Example.Text.Contains("--allow-changes"), "Missing build permission in example.");
                    Descendants(view).OfType<ScrollStack>().Single().ScrollControlIntoView(card);
                    Layout(960, 860, "manual");
                    Layout(710, 510, "manual-narrow");
                    card.Access.SelectedIndex = 0;
                }
                Click(card.Manual);
                Click(card.Connect);
                var state = manager.Inspect(client);
                Check(state.Server == AiFileStatus.Managed && state.PackageRoot == packages, "Connect failed.");
                Click(card.Test);
                Check(Descendants(card).OfType<Label>().Any(l => l.Visible && l.Text.Contains("responded. Read only.")),
                    "Real server check failed.");
            }
            Layout(960, 860, "connected");
            Layout(710, 510, "narrow");
            Check(File.Exists(Path.Combine(desktopApp, "claude_desktop_config.json")), "The Claude app was not connected.");
            Check(Descendants(view).OfType<Label>().Any(l => l.Text.Contains("\"Real 1.0.iptpkg\"")), "The example must use a real package.");
            var claude = cards[AiClient.ClaudeCode];
            Check(claude.Skill.Enabled, "Installed skill checkbox is disabled.");
            Check(claude.Access.SelectedIndex == 0 && manager.Inspect(AiClient.ClaudeCode).Access == AiAccess.Read, "Changes must be off by default.");
            claude.Access.SelectedIndex = 2;
            claude.Skill.Checked = false;
            packages = temp.CreateSubdirectory("New package folder").FullName;
            Click(claude.Folder);
            void Choose(string tool) => prompts.TaskChoice.SelectedItem = prompts.TaskChoice.Items.OfType<AiPrompt>().Single(p => p.Tool == tool);
            Click(claude.Prompts);
            Check(prompts.Preview.Text.Contains("Real 1.0.iptpkg") && prompts.TaskChoice.Items.Count == 3,
                "Unsaved folder or access changed the examples.");
            Click(claude.Connect);
            Check(prompts.TaskChoice.Items.Count == 3 && prompts.Package.Items.Count == 0 &&
                !prompts.Preview.Text.Contains(".iptpkg"), "An empty folder borrowed a package from another client.");
            File.WriteAllText(Path.Combine(packages, "Only Claude.iptpkg"), "{}");
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(packages, "Nested")).FullName, "A & B.iptpkg"), "{}");
            Click(refresh);
            Check(prompts.Client.Text == "Claude Code" && prompts.Package.Items.Count == 2 &&
                prompts.TaskChoice.Items.Count == AiPrompts.For(AiAccess.Upload).Count(), "Refresh lost the saved client or access.");
            prompts.Package.SelectedItem = Path.Combine("Nested", "A & B.iptpkg");
            Choose("ipt_document");
            Check(prompts.Preview.Text.Contains("documentation") && prompts.Preview.Text.Contains(@"Nested\A & B.iptpkg") &&
                !prompts.Preview.Text.Contains(temp.FullName), "Wrong package path in the Word prompt.");
            Choose("ipt_create");
            Check(!prompts.Package.Visible && prompts.Preview.Text.Contains("[setup file]"), "A new package does not need an existing one.");
            Check(claude.Root == packages && !claude.Skill.Checked, "Update or refresh failed.");
            Check(claude.Access.SelectedIndex == 2 && manager.Inspect(AiClient.ClaudeCode).Access == AiAccess.Upload, "Permission for changes was not saved.");
            Check(cards[AiClient.CopilotCli].Access.SelectedIndex == 0, "Permission leaked to another client.");
            Click(claude.Test);
            Check(Descendants(claude).OfType<Label>().Any(l => l.Visible && l.Text.Contains("upload requests available")),
                "The saved upload permission was not checked.");
            var openAi = cards[AiClient.Codex];
            openAi.Access.SelectedIndex = (int)AiAccess.Build;
            Click(openAi.Prompts);
            Check(prompts.Client.Text == "OpenAI Codex" && prompts.TaskChoice.Items.Count == 3 &&
                prompts.Package.Items.Count == 1 && prompts.Preview.Text.Contains("Real 1.0.iptpkg"),
                "Wrong client, folder or unsaved build access in the Codex example.");
            Click(openAi.Test);
            Check(Descendants(openAi).OfType<Label>().Any(l => l.Visible && l.Text.Contains("saved connection differs")),
                "Unsaved settings must not be reported as active.");
            Click(openAi.Connect);
            Click(openAi.Test);
            Check(Descendants(openAi).OfType<Label>().Any(l => l.Visible && l.Text.Contains("Word documentation and builds available.")),
                "The saved build permission was not checked.");
            Choose("ipt_document");
            Check(prompts.Preview.Text.Contains("documentation") && prompts.TaskChoice.Items.Count == AiPrompts.For(AiAccess.Build).Count(),
                "Missing Word prompt after saving build permission.");
            form.ClientSize = new Size(960, 820);
            Click(openAi.Prompts);
            Layout(960, 820, "prompts");
            form.ClientSize = new Size(710, 510);
            Click(claude.Prompts);
            Click(openAi.Prompts);
            var stack = Descendants(view).OfType<ScrollStack>().Single();
            Check(stack.ClientRectangle.Contains(stack.RectangleToClient(prompts.RectangleToScreen(prompts.ClientRectangle))),
                "The example prompt card was clipped after loading the folder.");
            Layout(710, 510, "prompts-narrow");
            prompts.Client.SelectedIndex = 1;
            prompts.Client.SelectedIndex = 3;
            Ready();
            Check(prompts.Client.Text == "GitHub Copilot" && prompts.TaskChoice.Items.Count == 3 &&
                prompts.Preview.Text.Contains("summarize") && !prompts.Preview.Text.Contains("Claude"),
                "Rapid client changes exposed another profile.");
            Click(openAi.Prompts);
            void Disconnect(AiClientCard card)
            {
                Click(card.Remove);
                Check(card.ConfirmRemove.Visible && manager.Inspect(card.Client).Server == AiFileStatus.Managed,
                    "Removal requires confirmation.");
                Click(card.ConfirmRemove);
                Check(!card.Remove.Enabled && !card.ConfirmRemove.Visible &&
                    manager.Inspect(card.Client).Server == AiFileStatus.Absent, "Removal failed.");
            }
            // The library: nothing by itself, per client, and only the one that is used now.
            Check(cards.Values.All(c => !c.Library.Visible), "A library choice without a library.");
            var library = Guid.NewGuid();
            libraries = new(library, ["Bakkerij Zuid", "Contoso"]);
            Click(refresh);
            Check(cards.Values.All(c => c.Library.Visible && c.Library.Access.SelectedIndex == 0 && !c.Library.Scope.Visible), "The library must be off by default.");
            openAi.Library.Access.SelectedIndex = 2;
            openAi.Library.Scope.SelectedIndex = 1;
            Click(openAi.Test);
            Check(Descendants(openAi).OfType<Label>().Any(l => l.Visible && l.Text.Contains("saved connection differs")), "An unsaved library was reported as active.");
            Click(openAi.Connect);
            Check(manager.Inspect(AiClient.Codex).Library == new AiLibrary(library, true, "Bakkerij Zuid") && manager.Inspect(AiClient.ClaudeCode).Library is null, "The library was not saved for this client only.");
            Click(openAi.Test);
            Check(Descendants(openAi).OfType<Label>().Any(l => l.Visible && l.Text.Contains("search the library and add packages")), "The library was not checked.");
            Click(openAi.Prompts);
            Choose("ipt_library_add");
            Descendants(view).OfType<ScrollStack>().Single().ScrollControlIntoView(openAi);
            Layout(960, 860, "library");
            Layout(710, 510, "library-narrow");
            form.ClientSize = new Size(960, 860);
            libraries = new(Guid.NewGuid(), []);
            Click(refresh);
            Check(openAi.Library.Outdated && openAi.Library.Access.SelectedIndex == 0 && Descendants(openAi).OfType<Label>().Any(l => l.Visible && l.Text.Contains("another library")), "The permission moved to another library.");
            Click(openAi.Connect);
            Check(manager.Inspect(AiClient.Codex).Library is null && !openAi.Library.Outdated, "The old library stayed.");
            if (accessOnly)
            {
                Click(openAi.Remove);
                Click(Descendants(openAi).OfType<ModernButton>().Single(b => b.Text == "Cancel"));
                Check(!openAi.ConfirmRemove.Visible && openAi.Test.Enabled, "Cancel changed the connection.");
                Disconnect(openAi);
                Check(!openAi.Prompts.Visible && prompts.Package.Items.Count == 0 && !prompts.Preview.Text.Contains(".iptpkg"),
                    "Disconnect left a package in the preview.");
                Check(manager.Inspect(AiClient.CopilotCli) is { Skill: AiFileStatus.Managed, Server: AiFileStatus.Managed },
                    "Removing Codex affected Copilot.");
                foreach (var card in cards.Values.Where(c => c != openAi)) Disconnect(card);
                Check(File.Exists(packageFile), "Package lost.");
                File.WriteAllText(Path.Combine(profile, ".claude.json"), manager.ManualSetup(claude.Client, server, packages, AiAccess.Read).Settings);
                Click(refresh);
                Check(claude.Blocked && !claude.Remove.Enabled && !claude.Connect.Enabled && claude.Manual.Enabled,
                    "Manual registration must be protected.");
                Console.WriteLine("AI access passed: manual setup, four probes, permissions, client-specific prompts, removal and shared skill.");
                return;
            }
            // Another AI tool: settings to copy, and a real server in this program.
            var other = Descendants(view).OfType<OtherAiCard>().Single();
            Check(!other.CopySettings.Enabled && !other.Start.Enabled && !other.CopyAddress.Enabled, "The other tool needs a folder first.");
            void Settle(Func<bool> done)
            {
                var timer = Stopwatch.StartNew();
                while (!done() && timer.Elapsed < TimeSpan.FromSeconds(15)) { Application.DoEvents(); Thread.Sleep(10); }
                Check(done(), "The card of the other tool did not finish: " + string.Join(" | ", Descendants(other).OfType<Label>().Select(l => l.Text)));
            }
            other.Folder.PerformClick();
            Settle(() => other.Enabled && other.CopySettings.Enabled);
            other.Access.SelectedIndex = 1;
            Settle(() => other.Enabled);
            other.CopySettings.PerformClick();
            Settle(() => other.Copied.Contains("--allow-changes") && other.Copied.Contains("--package-root"));
            Check(!other.Copied.Contains("--library"), "The other tool got a library.");
            other.Library.Access.SelectedIndex = 1;
            Settle(() => other.Enabled);
            other.CopySettings.PerformClick();
            Settle(() => other.Copied.Contains("--library") && other.Copied.Contains("\"read\"") && other.Copied.Contains("\"shared\""));
            other.Start.PerformClick();
            Settle(() => other.Enabled && LocalAiServer.Running && other.CopyAddress.Enabled);
            other.CopyAddress.PerformClick();
            var entry = System.Text.Json.Nodes.JsonNode.Parse(other.Copied)!["mcpServers"]!["intunepreptool"]!;
            using (var http = new HttpClient())
            {
                async Task<string> List(string? key)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, entry["url"]!.ToString()) { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", System.Text.Encoding.UTF8, "application/json") };
                    request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                    if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", key);
                    using var response = await http.SendAsync(request);
                    return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
                }
                var answer = Task.Run(() => List(entry["headers"]!["Authorization"]!.ToString())).GetAwaiter().GetResult();
                Check(answer.StartsWith("200") && answer.Contains("ipt_build") && !answer.Contains("ipt_publish"), "Unexpected answer: " + answer);
                Check(Task.Run(() => List(null)).GetAwaiter().GetResult().StartsWith("401"), "A tool without the key must be refused.");
            }
            Descendants(view).OfType<ScrollStack>().Single().ScrollControlIntoView(other);
            Layout(960, 860, "other");
            other.Start.PerformClick();
            Settle(() => other.Enabled && !LocalAiServer.Running);
            custom = true;
            Click(refresh);
            var codex = cards[AiClient.Codex];
            Check(codex.Blocked && !codex.Connect.Enabled && !codex.Test.Enabled, "Custom profile not blocked.");
            custom = false;
            Click(refresh);
            Disconnect(codex);
            Check(manager.Inspect(AiClient.CopilotCli).Skill == AiFileStatus.Managed, "Shared skill lost.");
            Disconnect(cards[AiClient.CopilotCli]);
            Disconnect(claude);
            Disconnect(cards[AiClient.ClaudeDesktop]);
            Check(cards.Keys.All(c => manager.Inspect(c).Server == AiFileStatus.Absent), "Remove failed.");
            File.WriteAllText(Path.Combine(profile, ".claude.json"), """{"mcpServers":{"intunepreptool":{"command":"external"}}}""");
            Click(refresh);
            Check(claude.Blocked && !claude.Connect.Enabled && !claude.Test.Enabled && !claude.Remove.Enabled,
                "External configuration not protected.");
            form.Controls.Remove(view);
            using var missing = new AiSkillsView(profile, Path.Combine(temp.FullName, "IntunePrepTool.exe"), _ => new(null, null, null));
            form.Controls.Add(missing);
            using var missingRefresh = (ModernButton)missing.CreateHeaderActions().Single();
            missing.OnActivated();
            var timeout = Stopwatch.StartNew();
            while (!missingRefresh.Enabled && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Check(missingRefresh.Enabled && Descendants(missing).OfType<AiClientCard>().All(c => !c.Test.Enabled && !c.Connect.Enabled),
                "Missing server must block connection.");
            Console.WriteLine("AI settings passed: 4 temporary profiles, 4 real MCP probes, another tool with a real local server, update, reload, removal, custom and external profile, missing server, 2 widths.");
        }
        finally
        {
            WindowsFormsSynchronizationContext.AutoInstall = true;
            SynchronizationContext.SetSynchronizationContext(null);
            temp.Delete(true);
        }
    }
}
