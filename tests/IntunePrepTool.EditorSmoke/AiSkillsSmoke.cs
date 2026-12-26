extern alias desktop;

using System.Diagnostics;
using IntunePrepTool.Core.Ai;
using desktop::IntunePrepTool.App.Views;
using desktop::IntunePrepTool.App.UI;

internal static partial class Program
{
    private static void CheckAiSkills(string appDirectory)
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
            using var form = new Form { ShowInTaskbar = false, Opacity = 0, ClientSize = new Size(960, 820) };
            using var view = new AiSkillsView(profile, server,
                c => new(c == AiClient.CopilotCli ? null : "demo.exe", "1.0", custom && c == AiClient.Codex ? "CODEX_HOME" : null),
                _ => packages);
            form.Controls.Add(view);
            form.Show();
            using var refresh = (ModernButton)view.CreateHeaderActions().Single();
            void Ready()
            {
                var timer = Stopwatch.StartNew();
                while (!refresh.Enabled)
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
            var cards = Descendants(view).OfType<AiClientCard>().ToDictionary(c => c.Client);
            Check(cards.Count == 4 && cards.Values.All(c => c.Root is null), "Expected four new profiles.");
            Check(cards.Values.All(c => c.Skill.Enabled), "Optional skill cannot be changed.");
            Check(!Directory.EnumerateFileSystemEntries(profile).Any(), "Viewing settings wrote to disk.");
            Layout(960, 820, "initial");
            var desktopApp = Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "Claude-Data", "claude_pzs8sxrjxfjjc")).FullName;
            Check(Descendants(view).OfType<Label>().Any(l => l.Text == "Use IntunePrepTool to list the packages in its folder."), "Example without a package is missing.");
            File.WriteAllText(Path.Combine(packages, "Real 1.0.iptpkg"), "{}");
            foreach (var (client, card) in cards)
            {
                Click(card.Connect);
                var state = manager.Inspect(client);
                Check(state.Server == AiFileStatus.Managed && state.PackageRoot == packages, "Connect failed.");
                Click(card.Test);
                Check(Descendants(card).OfType<Label>().Any(l => l.Visible && l.Text.Contains("responded.")),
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
            Click(claude.Connect);
            Click(refresh);
            Check(claude.Root == packages && !claude.Skill.Checked, "Update or refresh failed.");
            Check(claude.Access.SelectedIndex == 2 && manager.Inspect(AiClient.ClaudeCode).Access == AiAccess.Upload, "Permission for changes was not saved.");
            Check(cards[AiClient.CopilotCli].Access.SelectedIndex == 0, "Permission leaked to another client.");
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
            Click(codex.Remove);
            Check(manager.Inspect(AiClient.CopilotCli).Skill == AiFileStatus.Managed, "Shared skill lost.");
            Click(cards[AiClient.CopilotCli].Remove);
            Click(claude.Remove);
            Click(cards[AiClient.ClaudeDesktop].Remove);
            Check(cards.Keys.All(c => manager.Inspect(c).Server == AiFileStatus.Absent), "Remove failed.");
            File.WriteAllText(Path.Combine(profile, ".claude.json"), """{"mcpServers":{"intunepreptool":{"command":"external"}}}""");
            Click(refresh);
            Check(claude.Blocked && !claude.Connect.Enabled && !claude.Test.Enabled && !claude.Remove.Visible,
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
