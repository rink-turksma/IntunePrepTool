extern alias desktop;

using desktop::IntunePrepTool.App.Commands;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.UI;
using desktop::IntunePrepTool.App.Views;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Tests;

internal static partial class Program
{
    private sealed class FakeShell(AppServices services, Form window) : IShell
    {
        public AppServices Services => services;
        public CommandRegistry Commands { get; } = new();
        public IWin32Window Window => window;
        public void ShowView(AppView view) { }
        public void SetStatus(string text, bool busy = false) { }
        public Task RunBuildAsync(ProgressForm progress) => Task.CompletedTask;
        public void RefreshHeader() { }
    }

    /// <summary>Organizations / Customers: the fixed default for everyone, its log folders for a new customer and the active one.</summary>
    private static void CheckCustomers()
    {
        var temp = Directory.CreateTempSubdirectory("ipt customers ");
        // The settings of this page are saved. They belong to this check, not to the user.
        var file = AppPaths.SettingsFile;
        var saved = File.Exists(file) ? File.ReadAllBytes(file) : null;
        try
        {
            var customers = new JsonCustomerRepository(Path.Combine(temp.FullName, "customers.json"));
            var services = new AppServices
            {
                Settings = new AppSettings(), Customers = customers, Tenants = new JsonTenantRepository(Path.Combine(temp.FullName, "tenants.json")),
                Session = new AppSession(), Http = new HttpClient(new FakeIntune()), Modules = new PowerShellModuleScanner(), Prerequisites = null!
            };
            using var form = new Form { ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20), ClientSize = new Size(1000, 760) };
            var view = new CustomersView(new FakeShell(services, form));
            form.Controls.Add(view);
            form.Show();
            Application.DoEvents();
            void Check(bool success, string message)
            {
                if (!success) throw new InvalidOperationException(message + " " + string.Join(" | ", Descendants(view).Where(c => c.Visible && c.Text.Length > 0).Select(c => c.Text)));
            }
            ModernButton Button(string text) => Descendants(view).OfType<ModernButton>().Single(b => b.Text == text && b.Visible);
            TextBox Box(string placeholder) => Descendants(view).OfType<TextBox>().Single(b => b.PlaceholderText.StartsWith(placeholder));
            bool Shows(string text) => Descendants(view).Any(c => c.Visible && c.Text.Contains(text));
            void Render(string key)
            {
                Application.DoEvents();
                if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
                Directory.CreateDirectory(output);
                using var image = new Bitmap(view.Width, view.Height);
                view.DrawToBitmap(image, view.ClientRectangle);
                image.Save(Path.Combine(output, $"customers-{key}.png"));
            }
            var list = Descendants(view).OfType<ListBox>().Single();
            Check(view.Title == "Organizations / Customers" && list.Items.Count == 1 && Shows("The default.") && !Descendants(view).OfType<ModernButton>().Any(b => b.Text == "Delete" && b.Visible), "The default is not there.");
            Render("default");
            Box(@"C:\ProgramData").Text = @"C:\ProgramData\Shared\Logs";
            Button("Save changes").PerformClick();
            Check(customers.Default.SystemLogFolder == @"C:\ProgramData\Shared\Logs" && customers.GetAll().Count == 0 && Shows("start in Documents"), "The default was not saved without a folder.");

            view.CreateHeaderActions().OfType<ModernButton>().Single(b => b.Text == "New customer").PerformClick();
            Check(Box(@"C:\ProgramData").Text == @"C:\ProgramData\Shared\Logs" && !Shows("The default."), "A new customer starts with the log folders of the default.");
            Box("e.g. Contoso").Text = "All Organizations";
            Box(@"e.g. D:\").Text = Path.Combine(temp.FullName, "Contoso");
            Button("Create customer").PerformClick();
            Check(Shows("fixed entry") && customers.GetAll().Count == 0, "A customer with the name of the default.");
            Box("e.g. Contoso").Text = "Contoso";
            Button("Create customer").PerformClick();
            Check(services.Session.CustomerName == "Contoso" && list.Items.Count == 2, "The first customer is not active.");
            Render("customer");
            list.SelectedIndex = 0;
            Application.DoEvents();
            Button("Use for new packages").PerformClick();
            Check(services.Session.CustomerName is null && services.Settings.LastCustomer is null && Shows("for all organizations now"), "The default is not active.");
            Console.WriteLine("Organizations / Customers passed: the default for all organizations, its log folders for a new customer, a reserved name and the active one.");
        }
        finally
        {
            if (saved is not null) File.WriteAllBytes(file, saved);
            else File.Delete(file);
            temp.Delete(true);
        }
    }
}
