extern alias desktop;

using System.Text;
using IntunePrepTool.Core.Configuration;
using IntunePrepTool.Core.Customers;
using IntunePrepTool.Core.Packaging;
using IntunePrepTool.Core.Packaging.Components;
using IntunePrepTool.Core.Prerequisites;
using IntunePrepTool.Core.Tenants;
using IntunePrepTool.Core.Tests;
using desktop::IntunePrepTool.App.Shell;
using desktop::IntunePrepTool.App.UI;
using desktop::IntunePrepTool.App.Views;
using desktop::IntunePrepTool.App.Views.Editors;

internal static partial class Program
{
    /// <summary>Add existing app registration, with a fake sign-in, and the version option of WinGet and Chocolatey.</summary>
    private static void CheckExistingTenant()
    {
        const string id = "11111111-2222-3333-4444-555555555555", client = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", password = "a long password";
        var temp = Directory.CreateTempSubdirectory("ipt existing tenant ");
        string? thumbprint = null;
        void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }
        void Draw(Form form, string name)
        {
            if (Environment.GetEnvironmentVariable("IPT_RENDER_DIR") is not { Length: > 0 } output) return;
            Directory.CreateDirectory(output);
            using var image = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
            image.Save(Path.Combine(output, name + ".png"));
        }
        try
        {
            var pfx = Path.Combine(temp.FullName, "IntunePrepTool Contoso.pfx");
            using (var certificate = TenantCertificates.Create("Contoso", exportable: true)) thumbprint = certificate.Thumbprint;
            TenantCertificates.ExportPfx(thumbprint, pfx, password);
            TenantDetails.Write(new Tenant { Name = "Contoso", TenantId = id, ClientId = client, AppRegistrationName = "IntunePrepTool" }, pfx);
            TenantCertificates.Delete(thumbprint);

            var tenants = new JsonTenantRepository(Path.Combine(temp.FullName, "tenants.json"));
            var http = new HttpClient(new FakeIntune());
            var services = new AppServices
            {
                Settings = new AppSettings(), Customers = new JsonCustomerRepository(Path.Combine(temp.FullName, "customers.json")), Tenants = tenants,
                Session = new AppSession(), Http = http, Modules = new PowerShellModuleScanner(), Prerequisites = null!
            };
            var token = "x." + Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"tid":"{{id}}","roles":["DeviceManagementApps.ReadWrite.All"]}""")).TrimEnd('=') + ".x";
            WindowsFormsSynchronizationContext.AutoInstall = false;
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using (var form = new ExistingTenantForm(services, new ExistingTenantImport(http, (_, _) => Task.FromResult(token))) { Opacity = 0 })
            {
                form.Show();
                Application.DoEvents();
                TextBox Box(string label) => Descendants(form).OfType<TextBox>().Single(b => b.PlaceholderText == label);
                var add = Descendants(form).OfType<ModernButton>().Single(b => b.Text == "Add tenant");
                add.PerformClick();
                Check(form.Result is null && Descendants(form).OfType<InfoBar>().Single().Visible, "Missing details must be reported.");
                Draw(form, "tenant-existing-errors");
                Box("Certificate with private key (.pfx)").Text = pfx;
                Check(Box("e.g. Contoso").Text == "Contoso" && Descendants(form).OfType<TextBox>().Any(b => b.Text == client), "The details next to the .pfx must fill the form.");
                var secret = Descendants(form).OfType<TextBox>().Single(b => b.UseSystemPasswordChar);
                void Add()
                {
                    add.PerformClick();
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    while (!add.Enabled && timer.Elapsed < TimeSpan.FromSeconds(30)) { Application.DoEvents(); Thread.Sleep(10); }
                }
                secret.Text = "wrong";
                Add();
                Check(form.Result is null && tenants.GetAll().Count == 0, "A wrong password must not add a tenant.");
                Draw(form, "tenant-existing-password");
                secret.Text = password;
                Add();
                Check(form.Result is { Warning: null } && tenants.GetAll().Single().CertificateThumbprint == thumbprint, "The tenant was not saved.");
            }
            using (var stored = TenantCertificates.Find(thumbprint)) Check(stored is not null, "The certificate was not imported.");
            Console.WriteLine("Add existing app registration passed: missing details, details from the file, wrong password, added.");

            foreach (var component in new PackageComponent[] { new WingetComponent { PackageId = "7zip.7zip", Version = "24.09" }, new ChocolateyComponent { PackageId = "7zip" } })
            {
                using var window = new Form { ClientSize = new Size(900, 900), Opacity = 0, ShowInTaskbar = false };
                var editor = ComponentEditorFactory.Create(component, new PackageProject { Name = "Demo" });
                editor.Dock = DockStyle.Fill;
                window.Controls.Add(editor);
                window.Show();
                Application.DoEvents();
                var any = Descendants(window).OfType<ModernCheckBox>().Single(b => b.Text.StartsWith("Detect any version", StringComparison.Ordinal));
                Check(any.Enabled == component is WingetComponent, "The option only makes sense with a version.");
                Draw(window, "editor-" + component.Kind);
                any.Checked = true;
                Check(component is WingetComponent { DetectAnyVersion: true, MinimumVersion: null } or ChocolateyComponent { DetectAnyVersion: true }, "The option was not saved.");
            }
            Console.WriteLine("Version option of WinGet and Chocolatey passed.");
        }
        finally
        {
            WindowsFormsSynchronizationContext.AutoInstall = true;
            SynchronizationContext.SetSynchronizationContext(null);
            TenantCertificates.Delete(thumbprint);
            temp.Delete(true);
        }
    }
}
