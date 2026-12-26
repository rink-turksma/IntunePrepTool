using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Identity.Client;

namespace IntunePrepTool.Core.Tenants;

/// <summary>An app registration that exists already, for example made by IntunePrepTool on another PC.</summary>
public sealed record ExistingTenantRequest(string Name, string TenantId, string ClientId, string PfxPath, string Password, string? CustomPrivacyUrl)
{
    public IReadOnlyList<string> Validate(IReadOnlyList<Tenant> existing)
    {
        var errors = new Tenant { Name = Name, CustomPrivacyUrl = CustomPrivacyUrl }.Validate(existing, null).ToList();
        var tenant = TenantId.Trim();
        if (!Guid.TryParse(tenant, out _) && (!tenant.Contains('.') || Uri.CheckHostName(tenant) != UriHostNameType.Dns))
            errors.Add("Enter the tenant ID, or a domain of the tenant.");
        if (!Guid.TryParse(ClientId.Trim(), out var client)) errors.Add("Enter the client ID (application ID) of the app registration.");
        else if (existing.FirstOrDefault(t => Guid.TryParse(t.ClientId, out var id) && id == client) is { } same)
            errors.Add($"This app registration is already used by \"{same.Name}\".");
        if (!File.Exists(PfxPath.Trim())) errors.Add("Choose the .pfx file with the certificate.");
        return errors;
    }
}

/// <summary>The details of a tenant next to an exported .pfx, so they need not be typed on the other PC. No secrets.</summary>
public sealed record TenantDetails(string? Name, string? TenantId, string? ClientId, string? AppRegistrationName, string? TenantDomain, string? OrganizationName, string? CustomPrivacyUrl)
{
    public static string PathFor(string pfx) => Path.ChangeExtension(pfx, ".tenant.json");

    public static void Write(Tenant tenant, string pfx) => File.WriteAllText(PathFor(pfx), JsonSerializer.Serialize(
        new TenantDetails(tenant.Name, tenant.TenantId, tenant.ClientId, tenant.AppRegistrationName, tenant.TenantDomain, tenant.OrganizationName, tenant.CustomPrivacyUrl),
        new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Null when there is no such file or it cannot be read: the user can type the details.</summary>
    public static TenantDetails? Read(string pfx)
    {
        try
        {
            var file = new FileInfo(PathFor(pfx));
            return file.Exists && file.Length < 64 * 1024 ? JsonSerializer.Deserialize<TenantDetails>(File.ReadAllText(file.FullName)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }
}

/// <param name="Warning">The app registration can sign in, but cannot use Intune yet.</param>
public sealed record ExistingTenantResult(Tenant Tenant, string? Warning);

/// <summary>
/// Adds a tenant with an app registration that exists already. Nothing is created or changed in Entra ID: the certificate goes
/// into Cert:\CurrentUser\My and has to be able to sign in. When that fails, the certificate is removed again.
/// </summary>
public sealed class ExistingTenantImport(HttpClient http, Func<Tenant, CancellationToken, Task<string>>? acquireToken = null)
{
    private readonly Func<Tenant, CancellationToken, Task<string>> _acquireToken = acquireToken ?? new TenantConnection(http).AcquireTokenAsync;

    public async Task<ExistingTenantResult> AddAsync(ExistingTenantRequest request, IProgress<string>? progress, CancellationToken ct)
    {
        var pfx = Path.GetFullPath(request.PfxPath.Trim());
        progress?.Report("Reading the certificate…");
        var (thumbprint, expires) = Inspect(pfx, request.Password);
        bool present;
        using (var stored = TenantCertificates.Find(thumbprint)) present = stored is not null;
        if (!present)
        {
            progress?.Report("Adding the certificate to Cert:\\CurrentUser\\My…");
            TenantCertificates.ImportPfx(pfx, request.Password);
        }
        try
        {
            var details = TenantDetails.Read(pfx);
            if (!string.Equals(details?.ClientId?.Trim(), request.ClientId.Trim(), StringComparison.OrdinalIgnoreCase)) details = null;
            var tenant = new Tenant
            {
                Name = request.Name.Trim(),
                TenantId = request.TenantId.Trim(),
                ClientId = request.ClientId.Trim(),
                AppRegistrationName = string.IsNullOrWhiteSpace(details?.AppRegistrationName) ? "Existing app registration" : details.AppRegistrationName.Trim(),
                TenantDomain = details?.TenantDomain,
                OrganizationName = details?.OrganizationName,
                CertificateThumbprint = thumbprint,
                CertificateExpiresUtc = expires,
                CustomPrivacyUrl = string.IsNullOrWhiteSpace(request.CustomPrivacyUrl) ? null : request.CustomPrivacyUrl.Trim()
            };

            progress?.Report("Signing in with the certificate…");
            string token;
            try { token = await _acquireToken(tenant, ct).ConfigureAwait(false); }
            catch (MsalException ex) { throw new InvalidOperationException(Explain(ex), ex); }
            tenant.Permissions = TenantConnection.Roles(token).ToList();
            // The token names the tenant by its ID, also when a domain was entered.
            if (Guid.TryParse(TenantConnection.Claim(token, "tid"), out var id)) tenant.TenantId = id.ToString();
            progress?.Report(tenant.Permissions.Count == 0 ? "Signed in. The app registration has no permissions."
                : "Signed in. Permissions: " + string.Join(", ", tenant.Permissions));

            progress?.Report("Reading Intune apps…");
            try
            {
                await new GraphApi(http, token).GetAsync("deviceAppManagement/mobileApps?$top=1&$select=id", ct).ConfigureAwait(false);
                tenant.LastTestedUtc = DateTime.UtcNow;
                return new ExistingTenantResult(tenant, null);
            }
            catch (GraphException ex) { return new ExistingTenantResult(tenant, ex.Message); }
        }
        catch
        {
            if (!present) TenantCertificates.Delete(thumbprint);
            throw;
        }
    }

    private static (string Thumbprint, DateTime ExpiresUtc) Inspect(string pfx, string password)
    {
        // Only looking: the key stays in memory.
        X509Certificate2 certificate;
        try { certificate = X509CertificateLoader.LoadPkcs12FromFile(pfx, password, X509KeyStorageFlags.EphemeralKeySet); }
        catch (CryptographicException ex) { throw new InvalidOperationException("The .pfx file could not be opened. Check the password.", ex); }
        using (certificate)
        {
            if (!certificate.HasPrivateKey) throw new InvalidOperationException("The file does not contain a private key.");
            var expires = certificate.NotAfter.ToUniversalTime();
            if (expires <= DateTime.UtcNow) throw new InvalidOperationException($"The certificate expired on {expires.ToLocalTime():D}. Export a newer one on the other PC.");
            return (certificate.Thumbprint, expires);
        }
    }

    internal static string Explain(MsalException ex)
    {
        bool Has(string code) => ex.Message.Contains(code, StringComparison.Ordinal);
        if (Has("AADSTS700027")) return "This certificate does not belong to the app registration, or it was replaced there. Export the current one on the other PC.";
        if (Has("AADSTS700016")) return "There is no app registration with this client ID in this tenant.";
        if (Has("AADSTS90002") || Has("AADSTS900023")) return "This tenant was not found. Check the tenant ID.";
        return ex.Message;
    }
}
