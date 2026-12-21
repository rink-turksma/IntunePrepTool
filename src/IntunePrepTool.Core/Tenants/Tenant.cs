using IntunePrepTool.Core.Configuration;

namespace IntunePrepTool.Core.Tenants;

/// <summary>
/// An Entra ID tenant with the app registration IntunePrepTool uses to upload to Intune.
/// Authentication uses a certificate in the current user's certificate store (Cert:\CurrentUser\My);
/// no secret is stored anywhere. Only the thumbprint is saved here.
/// </summary>
public sealed class Tenant
{
    public string Name { get; set; } = string.Empty;
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Default domain, e.g. contoso.onmicrosoft.com (information only).</summary>
    public string? TenantDomain { get; set; }

    /// <summary>Organization name from Entra ID (information only).</summary>
    public string? OrganizationName { get; set; }

    public string ClientId { get; set; } = string.Empty;
    public string AppRegistrationName { get; set; } = string.Empty;

    /// <summary>Object ID of the app registration (needed to renew the certificate).</summary>
    public string? ApplicationObjectId { get; set; }

    public string CertificateThumbprint { get; set; } = string.Empty;
    public DateTime? CertificateExpiresUtc { get; set; }

    /// <summary>Privacy URL for apps uploaded to this tenant (Company Portal). Empty = none.</summary>
    public string? CustomPrivacyUrl { get; set; }

    /// <summary>Application permissions granted to the app registration (for display).</summary>
    public List<string> Permissions { get; set; } = [];

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastTestedUtc { get; set; }

    public override string ToString() => Name;

    public IReadOnlyList<string> Validate(IEnumerable<Tenant> existing, string? originalName)
    {
        var errors = new List<string>();
        var name = Name.Trim();
        if (name.Length == 0)
            errors.Add("Enter a name for the tenant.");
        else if (existing.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)
                                   && !string.Equals(t.Name, originalName, StringComparison.OrdinalIgnoreCase)))
            errors.Add($"A tenant named \"{name}\" already exists.");

        if (!string.IsNullOrWhiteSpace(CustomPrivacyUrl) &&
            (!Uri.TryCreate(CustomPrivacyUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")))
            errors.Add("The privacy URL must be a full http(s) address.");
        return errors;
    }
}

public interface ITenantRepository
{
    IReadOnlyList<Tenant> GetAll();
    Tenant? Find(string name);

    /// <summary>Saves a tenant. Pass <paramref name="originalName"/> when it was renamed.</summary>
    void Save(Tenant tenant, string? originalName = null);

    void Delete(string name);
}

/// <summary>Tenants in %USERPROFILE%\.IntunePrepTool\2.0\tenants.json (no secrets).</summary>
public sealed class JsonTenantRepository(string? path = null) : ITenantRepository
{
    private readonly string _path = path ?? AppPaths.TenantsFile;

    public IReadOnlyList<Tenant> GetAll() =>
        JsonFileStore.Load<List<Tenant>>(_path).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public Tenant? Find(string name) =>
        GetAll().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public void Save(Tenant tenant, string? originalName = null)
    {
        if (string.IsNullOrWhiteSpace(tenant.Name)) throw new ArgumentException("Tenant name is required.", nameof(tenant));
        tenant.Name = tenant.Name.Trim();
        tenant.CustomPrivacyUrl = string.IsNullOrWhiteSpace(tenant.CustomPrivacyUrl) ? null : tenant.CustomPrivacyUrl.Trim();
        var all = GetAll()
            .Where(t => !string.Equals(t.Name, tenant.Name, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(t.Name, originalName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        all.Add(tenant);
        JsonFileStore.Save(_path, all);
    }

    public void Delete(string name) =>
        JsonFileStore.Save(_path, GetAll().Where(t => !string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).ToList());
}
