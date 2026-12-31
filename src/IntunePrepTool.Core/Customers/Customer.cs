using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IntunePrepTool.Core.Configuration;

namespace IntunePrepTool.Core.Customers;

/// <summary>Kinds of folders every customer gets below its root folder.</summary>
public enum CustomerFolderKind
{
    Packages,
    Downloads,
    BuildingBlocks
}

/// <summary>A folder below the customer's root folder (created automatically).</summary>
public sealed record CustomerFolder(CustomerFolderKind Kind, string DisplayName, string Description, string Path);

/// <summary>
/// A customer. You only choose the root folder; the package source, download and Building Blocks
/// folders are fixed subfolders of it, so every customer has the same, predictable layout.
/// </summary>
public sealed partial class Customer
{
    public const string PackagesFolderName = "Packages";
    public const string DownloadsFolderName = "Downloads";
    public const string BuildingBlocksFolderName = "BuildingBlocks";

    /// <summary>
    /// Shown for a package that is for everyone. It is a fixed entry with folders and log folders of its own. Packages and the library
    /// store it as no customer, so nothing on a device or in a tenant gets the name of one customer.
    /// </summary>
    public const string AllName = "All organizations";

    /// <summary>What a name in a field means: null for the package of everyone.</summary>
    public static string? Named(string? text) => string.IsNullOrWhiteSpace(text) || IsAll(text) ? null : text.Trim();
    public static bool IsAll(string? name) => AllName.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public string Name { get; set; } = string.Empty;

    /// <summary>The folder chosen by the user (local path or UNC share).</summary>
    public string RootFolder { get; set; } = string.Empty;

    public const string DefaultSystemLogFolder = @"C:\ProgramData\IntunePrepTool\Logs";
    public const string DefaultUserLogFolder = @"%LOCALAPPDATA%\IntunePrepTool\Logs";

    /// <summary>
    /// Log folder of the scripts in the System app (they run as SYSTEM). Environment variables are expanded on the device.
    /// </summary>
    public string SystemLogFolder { get; set; } = DefaultSystemLogFolder;

    /// <summary>
    /// Log folder of the scripts in the User app. They run as the signed-in user without admin rights,
    /// so the default is in the user's profile. Environment variables are expanded on the device.
    /// </summary>
    public string UserLogFolder { get; set; } = DefaultUserLogFolder;

    /// <summary>Tenant (from the tenant list) used for uploads for this customer.</summary>
    public string? DefaultTenantName { get; set; }

    /// <summary>Package sources and .iptpkg files.</summary>
    [JsonIgnore] public string PackageFolder => Sub(PackagesFolderName);

    /// <summary>Installers downloaded with Winget, Chocolatey or Evergreen.</summary>
    [JsonIgnore] public string DownloadFolder => Sub(DownloadsFolderName);

    /// <summary>Reusable Building Blocks (registry, shortcuts, files and folders).</summary>
    [JsonIgnore] public string BuildingBlocksFolder => Sub(BuildingBlocksFolderName);

    [JsonIgnore]
    public IReadOnlyList<CustomerFolder> Folders =>
    [
        new(CustomerFolderKind.Packages, "Package source", "Package sources, scripts and .intunewin files.", PackageFolder),
        new(CustomerFolderKind.Downloads, "Downloads", "Installers downloaded with Winget, Chocolatey or Evergreen.", DownloadFolder),
        new(CustomerFolderKind.BuildingBlocks, "Building Blocks", "Reusable registry, shortcut, file and folder blocks.", BuildingBlocksFolder),
    ];

    /// <summary>Creates the root folder and its subfolders when they do not exist yet.</summary>
    public void EnsureFolders()
    {
        foreach (var folder in Folders.Where(f => f.Path.Length > 0))
            Directory.CreateDirectory(folder.Path);
    }

    /// <summary>Checks the customer before saving. <paramref name="originalName"/> is the name before editing (null for a new customer).</summary>
    public IReadOnlyList<string> Validate(IEnumerable<Customer> existing, string? originalName)
    {
        var errors = new List<string>();
        var name = Name.Trim();
        var all = IsAll(originalName);

        if (IsAll(name) != all)
            errors.Add($"\"{AllName}\" is the fixed entry for packages that are for everyone. Choose another name.");
        else if (name.Length == 0)
            errors.Add("Enter a name for the customer.");
        else if (name.IndexOfAny(InvalidNameChars) >= 0 || name.Any(char.IsControl))
            errors.Add("The name cannot contain < > : \" / \\ | ? *");
        else if (existing.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)
                                   && !string.Equals(c.Name, originalName, StringComparison.OrdinalIgnoreCase)))
            errors.Add($"A customer named \"{name}\" already exists.");

        if (string.IsNullOrWhiteSpace(RootFolder))
        {
            // Without one, shared packages start in Documents, as before.
            if (!all) errors.Add("Choose the customer folder.");
        }
        else if (!IsAbsoluteWindowsPath(RootFolder.Trim()))
            errors.Add(@"The customer folder must be a full path, such as D:\Customers\Contoso or \\server\share\Contoso.");

        if (!IsDeviceFolder(SystemLogFolder))
            errors.Add(@"The System log folder must be a full path, such as C:\ProgramData\IntunePrepTool\Logs.");
        if (!IsDeviceFolder(UserLogFolder))
            errors.Add(@"The User log folder must be a full path, such as %LOCALAPPDATA%\IntunePrepTool\Logs.");

        return errors;
    }

    /// <summary>
    /// Notes that do not block saving, e.g. a User log folder in a location where standard users cannot write.
    /// </summary>
    public IReadOnlyList<string> Warnings()
    {
        var user = UserLogFolder.Trim();
        string[] machineFolders = [@"C:\Program Files", @"C:\Windows", "%ProgramFiles", "%SystemRoot%", "%windir%"];
        return machineFolders.Any(f => user.StartsWith(f, StringComparison.OrdinalIgnoreCase))
            ? ["The User log folder is in a system location. Scripts in the User app run without admin rights and cannot write there."]
            : [];
    }

    /// <summary>A full path or a path that starts with an environment variable (%LOCALAPPDATA%\...).</summary>
    public static bool IsDeviceFolder(string? path)
    {
        var p = path?.Trim() ?? string.Empty;
        return IsAbsoluteWindowsPath(p) || EnvironmentPathRegex().IsMatch(p);
    }

    /// <summary>Drive path (C:\...) or UNC path (\\server\share...). Works the same on every OS (for tests).</summary>
    public static bool IsAbsoluteWindowsPath(string path) => AbsolutePathRegex().IsMatch(path);

    public override string ToString() => Name;

    private string Sub(string name) =>
        string.IsNullOrWhiteSpace(RootFolder) ? string.Empty : RootFolder.Trim().TrimEnd('\\', '/') + "\\" + name;

    [GeneratedRegex(@"^%[A-Za-z_][A-Za-z0-9_()]*%(\\|$)")]
    private static partial Regex EnvironmentPathRegex();

    [GeneratedRegex(@"^([A-Za-z]:\\|\\\\[^\\/:*?""<>|]+\\[^\\/:*?""<>|]+)")]
    private static partial Regex AbsolutePathRegex();
}

public interface ICustomerRepository
{
    /// <summary>The customers with a name. <see cref="Default"/> is not one of them.</summary>
    IReadOnlyList<Customer> GetAll();

    /// <summary>For packages of everyone (<see cref="Customer.AllName"/>). Always there, with the standard log folders until somebody changes it.</summary>
    Customer Default { get; }

    /// <summary>The settings for a package: the customer with this name, or the default without a name. Null = not known on this PC.</summary>
    Customer? For(string? name) => Customer.Named(name) is { } own ? Find(own) : Default;

    Customer? Find(string name);

    /// <summary>Saves a customer. Pass <paramref name="originalName"/> when the customer was renamed.</summary>
    void Save(Customer customer, string? originalName = null);

    void Delete(string name);
}

/// <summary>Customers stored in %USERPROFILE%\.IntunePrepTool\2.0\customers.json.</summary>
public sealed class JsonCustomerRepository(string? path = null) : ICustomerRepository
{
    private readonly string _path = path ?? AppPaths.CustomersFile;

    /// <summary>A file of its own, so an older version does not show it as a customer.</summary>
    private string DefaultPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_path))!, "customer-default.json");

    public Customer Default
    {
        get
        {
            var saved = JsonFileStore.Load<Customer>(DefaultPath);
            saved.Name = Customer.AllName;
            return saved;
        }
    }

    public IReadOnlyList<Customer> GetAll() =>
        JsonFileStore.Load<List<Customer>>(_path).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public Customer? Find(string name) =>
        GetAll().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(Customer customer, string? originalName = null)
    {
        if (string.IsNullOrWhiteSpace(customer.Name))
            throw new ArgumentException("Customer name is required.", nameof(customer));

        customer.Name = customer.Name.Trim();
        customer.RootFolder = customer.RootFolder.Trim();
        customer.SystemLogFolder = customer.SystemLogFolder.Trim();
        customer.UserLogFolder = customer.UserLogFolder.Trim();
        if (Customer.IsAll(customer.Name))
        {
            JsonFileStore.Save(DefaultPath, customer);
            return;
        }

        var all = GetAll()
            .Where(c => !string.Equals(c.Name, customer.Name, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c.Name, originalName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        all.Add(customer);
        JsonFileStore.Save(_path, all);
    }

    public void Delete(string name)
    {
        var all = GetAll().Where(c => !string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        JsonFileStore.Save(_path, all);
    }
}
