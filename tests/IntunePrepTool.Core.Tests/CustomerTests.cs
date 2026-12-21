using IntunePrepTool.Core.Customers;
using Xunit;

namespace IntunePrepTool.Core.Tests;

public sealed class CustomerTests
{
    [Fact]
    public void Subfolders_follow_the_root_folder()
    {
        var customer = new Customer { Name = "Contoso", RootFolder = @"D:\Customers\Contoso\" };

        Assert.Equal(@"D:\Customers\Contoso\Packages", customer.PackageFolder);
        Assert.Equal(@"D:\Customers\Contoso\Downloads", customer.DownloadFolder);
        Assert.Equal(@"D:\Customers\Contoso\BuildingBlocks", customer.BuildingBlocksFolder);
        Assert.Equal(3, customer.Folders.Count);
    }

    [Fact]
    public void No_root_means_no_subfolders()
    {
        var customer = new Customer { Name = "Contoso" };
        Assert.Equal(string.Empty, customer.PackageFolder);
    }

    [Theory]
    [InlineData(@"D:\Customers\Contoso", true)]
    [InlineData(@"\\fileserver\share\Contoso", true)]
    [InlineData(@"Customers\Contoso", false)]
    [InlineData(@"\\fileserver", false)]
    public void Root_must_be_a_full_path(string root, bool valid)
    {
        var customer = new Customer { Name = "Contoso", RootFolder = root };
        Assert.Equal(valid, customer.Validate([], null).Count == 0);
    }

    [Fact]
    public void Duplicate_names_are_rejected_except_for_the_customer_itself()
    {
        var existing = new[] { new Customer { Name = "Contoso", RootFolder = @"D:\C" } };
        var customer = new Customer { Name = "contoso", RootFolder = @"D:\C" };

        Assert.NotEmpty(customer.Validate(existing, null));
        Assert.Empty(customer.Validate(existing, "Contoso"));
    }

    [Theory]
    [InlineData(@"C:\ProgramData\IntunePrepTool\Logs", true)]
    [InlineData(@"%LOCALAPPDATA%\IntunePrepTool\Logs", true)]
    [InlineData(@"%LOCALAPPDATA%", true)]
    [InlineData(@"Logs", false)]
    [InlineData(@"%%\Logs", false)]
    public void Log_folders_accept_full_paths_and_environment_variables(string path, bool valid) =>
        Assert.Equal(valid, Customer.IsDeviceFolder(path));

    [Fact]
    public void New_customers_get_separate_system_and_user_log_folders()
    {
        var customer = new Customer();
        Assert.Equal(@"C:\ProgramData\IntunePrepTool\Logs", customer.SystemLogFolder);
        Assert.Equal(@"%LOCALAPPDATA%\IntunePrepTool\Logs", customer.UserLogFolder);
    }

    [Fact]
    public void User_log_folder_in_program_files_gives_a_warning()
    {
        var customer = new Customer { UserLogFolder = @"C:\Program Files\Contoso\Logs" };
        Assert.Single(customer.Warnings());
        Assert.Empty(new Customer().Warnings());
    }

    [Fact]
    public void Repository_renames_without_leaving_the_old_entry()
    {
        var path = Path.Combine(Path.GetTempPath(), $"customers-{Guid.NewGuid():N}.json");
        try
        {
            var repository = new JsonCustomerRepository(path);
            repository.Save(new Customer { Name = "Contoso", RootFolder = @"D:\C" });
            repository.Save(new Customer { Name = "Contoso Ltd", RootFolder = @"D:\C" }, originalName: "Contoso");

            var all = repository.GetAll();
            Assert.Single(all);
            Assert.Equal("Contoso Ltd", all[0].Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Legacy_csv_is_parsed()
    {
        const string csv = "\"customername\",\"customPrivacyURL\",\"logfoldertarget\",\"packagefolder\",\"tenanturl\",\"downloadpath\",\"buildingblockspath\"\r\n" +
                           "\"Contoso\",\"\",\"C:\\ProgramData\\Contoso\\Logs\",\"D:\\Sources\\Contoso\",\"\",\"D:\\Downloads\",\"D:\\BB\"\r\n" +
                           "\"Fabrikam\",\"\",\"Enter log directory used by scripting\",\"D:\\Sources\\Fabrikam\",\"\",\"\",\"\"\r\n";

        var customers = LegacyCustomerImport.Parse(csv);

        Assert.Equal(2, customers.Count);
        var contoso = customers[0].ToCustomer();
        Assert.Equal(@"D:\Sources\Contoso", contoso.RootFolder);
        Assert.Equal(@"C:\ProgramData\Contoso\Logs", contoso.SystemLogFolder);
        Assert.Equal(Customer.DefaultUserLogFolder, contoso.UserLogFolder);
        Assert.Equal(Customer.DefaultSystemLogFolder, customers[1].ToCustomer().SystemLogFolder);
    }
}
