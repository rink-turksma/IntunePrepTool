using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IntunePrepTool.Core.Tenants;

public enum CertificateState
{
    Valid,
    ExpiresSoon,
    Expired,
    Missing
}

/// <summary>
/// Self-signed certificates for app registrations, stored in the current user's personal store
/// (Cert:\CurrentUser\My). The private key never leaves this PC unless export was allowed when it was created.
/// </summary>
public static class TenantCertificates
{
    public const int ValidityYears = 2;
    public const int WarningDays = 30;

    /// <summary>Creates an RSA 2048 certificate and stores it with a persisted private key.</summary>
    public static X509Certificate2 Create(string tenantName, bool exportable, DateTimeOffset? now = null)
    {
        var start = (now ?? DateTimeOffset.UtcNow).AddMinutes(-5);
        var safe = string.Concat(tenantName.Where(c => char.IsLetterOrDigit(c) || c is '-' or '.' or ' ')).Trim();
        var subject = new X500DistinguishedName($"CN=IntunePrepTool {(safe.Length > 0 ? safe : "tenant")} {start:yyyy-MM-dd}");

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using var created = request.CreateSelfSigned(start, start.AddYears(ValidityYears));

        // Re-import so the key is persisted in the user's key store (CreateSelfSigned keys are ephemeral).
        var flags = X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet;
        if (exportable) flags |= X509KeyStorageFlags.Exportable;
        var pfx = created.Export(X509ContentType.Pkcs12);
        try
        {
            var stored = X509CertificateLoader.LoadPkcs12(pfx, null, flags);
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(stored);
            return stored;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    /// <summary>The certificate with its private key, or null when it is not on this PC.</summary>
    public static X509Certificate2? Find(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint)) return null;
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint.Trim(), validOnly: false);
        var certificate = found.OfType<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey);
        foreach (var other in found.OfType<X509Certificate2>().Where(c => !ReferenceEquals(c, certificate))) other.Dispose();
        return certificate;
    }

    public static CertificateState State(Tenant tenant, DateTime? utcNow = null)
    {
        using var certificate = Find(tenant.CertificateThumbprint);
        if (certificate is null) return CertificateState.Missing;
        return State(certificate.NotAfter.ToUniversalTime(), utcNow ?? DateTime.UtcNow);
    }

    public static CertificateState State(DateTime notAfterUtc, DateTime utcNow) =>
        notAfterUtc <= utcNow ? CertificateState.Expired
        : notAfterUtc <= utcNow.AddDays(WarningDays) ? CertificateState.ExpiresSoon
        : CertificateState.Valid;

    public static bool Delete(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint)) return false;
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
        var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint.Trim(), validOnly: false);
        foreach (var certificate in found.OfType<X509Certificate2>())
        {
            store.Remove(certificate);
            certificate.Dispose();
        }
        return found.Count > 0;
    }

    /// <summary>Exports certificate and private key as a password-protected PFX (only when export was allowed).</summary>
    public static void ExportPfx(string thumbprint, string path, string password)
    {
        using var certificate = Find(thumbprint) ?? throw new InvalidOperationException("The certificate is not on this PC.");
        byte[] bytes;
        try
        {
            bytes = certificate.Export(X509ContentType.Pkcs12, password);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("The private key of this certificate cannot be exported. It was created without export permission.", ex);
        }
        try { File.WriteAllBytes(path, bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Imports a PFX exported on another PC into Cert:\CurrentUser\My and returns its thumbprint.</summary>
    public static string ImportPfx(string path, string password)
    {
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(path, password,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        if (!certificate.HasPrivateKey) throw new InvalidOperationException("The file does not contain a private key.");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(certificate);
        return certificate.Thumbprint;
    }
}
