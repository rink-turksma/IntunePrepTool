using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Identity.Client;

namespace IntunePrepTool.Core.Tenants;

/// <summary>Delegated sign-in of an administrator; the result is used once to set up the app registration.</summary>
public sealed record AdminSession(string AccessToken, string TenantId, string Account);

public interface IAdminSignIn
{
    /// <param name="tenant">Domain or tenant ID to sign in to, or null for the account's home tenant.</param>
    Task<AdminSession> SignInAsync(string? tenant, IReadOnlyList<string> scopes, CancellationToken ct);
}

/// <summary>
/// Interactive sign-in in the default browser with MSAL.NET, using the public client of
/// "Microsoft Graph Command Line Tools" (the same app Connect-MgGraph uses). No token is cached on disk.
/// </summary>
public sealed class MsalAdminSignIn : IAdminSignIn
{
    public const string GraphCommandLineToolsClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e";

    public async Task<AdminSession> SignInAsync(string? tenant, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var app = PublicClientApplicationBuilder.Create(GraphCommandLineToolsClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, string.IsNullOrWhiteSpace(tenant) ? "organizations" : tenant.Trim())
            .WithRedirectUri("http://localhost")
            .Build();
        var result = await app.AcquireTokenInteractive(scopes.Select(s => "https://graph.microsoft.com/" + s))
            .WithUseEmbeddedWebView(false)
            .WithPrompt(Prompt.SelectAccount)
            .ExecuteAsync(ct).ConfigureAwait(false);
        return new AdminSession(result.AccessToken, result.TenantId, result.Account?.Username ?? "administrator");
    }
}

/// <summary>What the user entered in "Add tenant".</summary>
public sealed record TenantRequest(string Name, string AppRegistrationName, string? TenantHint, string? CustomPrivacyUrl, bool AllowCertificateExport);

/// <summary>
/// Creates the app registration IntunePrepTool uses for uploads: a self-signed certificate in
/// Cert:\CurrentUser\My, an application with that certificate as its only credential, the service principal,
/// and admin consent for the application permissions. Replaces the 1.x AddAppRegPlainText.exe (client secret).
/// </summary>
public sealed class TenantProvisioner(HttpClient http)
{
    public const string GraphAppId = "00000003-0000-0000-c000-000000000000";

    /// <summary>Delegated permissions of the administrator during setup.</summary>
    public static readonly IReadOnlyList<string> AdminScopes = ["Application.ReadWrite.All", "AppRoleAssignment.ReadWrite.All", "Organization.Read.All"];

    /// <summary>
    /// Application permissions of the app registration (least privilege):
    /// DeviceManagementApps.ReadWrite.All – upload Win32 apps, relationships and assignments;
    /// Group.Read.All – find Entra groups for assignments;
    /// DeviceManagementConfiguration.Read.All – read Intune assignment filters (device filters).
    /// </summary>
    public static readonly IReadOnlyList<string> ApplicationPermissions =
        ["DeviceManagementApps.ReadWrite.All", "Group.Read.All", "DeviceManagementConfiguration.Read.All"];

    /// <summary>Permissions IntunePrepTool needs that this tenant's app registration does not have yet.</summary>
    public static IReadOnlyList<string> MissingPermissions(Tenant tenant) =>
        ApplicationPermissions.Where(p => !tenant.Permissions.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Brings the permissions of an existing app registration up to date (e.g. after an IntunePrepTool update
    /// added one): adds missing application permissions to the app registration and grants admin consent.
    /// Existing permissions are kept. Returns the permissions that were added.
    /// </summary>
    public async Task<IReadOnlyList<string>> UpdatePermissionsAsync(Tenant tenant, IAdminSignIn signIn, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Sign in with an administrator account in the browser window…");
        var session = await signIn.SignInAsync(tenant.TenantId, AdminScopes, ct).ConfigureAwait(false);
        progress?.Report($"Signed in as {session.Account}.");
        var graph = new GraphApi(http, session.AccessToken);
        var (graphSpId, roleIds) = await ReadGraphRolesAsync(graph, progress, ct).ConfigureAwait(false);

        var application = await graph.GetAsync($"applications(appId='{tenant.ClientId}')?$select=id,requiredResourceAccess", ct).ConfigureAwait(false);
        var objectId = Value(application, "id");
        var resources = application["requiredResourceAccess"]?.AsArray() ?? [];
        var graphResource = resources.FirstOrDefault(r => r?["resourceAppId"]?.GetValue<string>() == GraphAppId) as JsonObject;
        var declared = (graphResource?["resourceAccess"]?.AsArray() ?? [])
            .Select(a => a?["id"]?.GetValue<string>()).Where(id => id is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (roleIds.Values.Any(id => !declared.Contains(id)))
        {
            progress?.Report("Adding the permissions to the app registration…");
            var updated = new JsonArray();
            foreach (var resource in resources)
                if (resource?["resourceAppId"]?.GetValue<string>() != GraphAppId) updated.Add(JsonNode.Parse(resource!.ToJsonString()));
            var access = new JsonArray();
            foreach (var item in graphResource?["resourceAccess"]?.AsArray() ?? []) access.Add(JsonNode.Parse(item!.ToJsonString()));
            foreach (var id in roleIds.Values.Where(id => !declared.Contains(id))) access.Add(new JsonObject { ["id"] = id, ["type"] = "Role" });
            updated.Add(new JsonObject { ["resourceAppId"] = GraphAppId, ["resourceAccess"] = access });
            await graph.PatchAsync($"applications/{objectId}", new JsonObject { ["requiredResourceAccess"] = updated }, ct).ConfigureAwait(false);
        }

        var servicePrincipalId = Value(await graph.GetAsync($"servicePrincipals(appId='{tenant.ClientId}')?$select=id", ct).ConfigureAwait(false), "id");
        var granted = ((await graph.GetAsync($"servicePrincipals/{servicePrincipalId}/appRoleAssignments", ct).ConfigureAwait(false))["value"]?.AsArray() ?? [])
            .Where(a => a?["resourceId"]?.GetValue<string>() == graphSpId)
            .Select(a => a?["appRoleId"]?.GetValue<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var (name, roleId) in roleIds)
        {
            if (granted.Contains(roleId)) continue;
            progress?.Report($"Granting admin consent for {name}…");
            await graph.PostAsync($"servicePrincipals/{graphSpId}/appRoleAssignedTo", new JsonObject
            {
                ["principalId"] = servicePrincipalId,
                ["resourceId"] = graphSpId,
                ["appRoleId"] = roleId
            }, ct).ConfigureAwait(false);
            added.Add(name);
        }
        tenant.ApplicationObjectId = objectId;
        tenant.Permissions = roleIds.Keys.ToList();
        progress?.Report(added.Count == 0 ? "All permissions were already granted." : $"Granted: {string.Join(", ", added)}.");
        return added;
    }

    public async Task<Tenant> CreateAsync(TenantRequest request, IAdminSignIn signIn, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Sign in with an administrator account in the browser window…");
        var session = await signIn.SignInAsync(request.TenantHint, AdminScopes, ct).ConfigureAwait(false);
        progress?.Report($"Signed in as {session.Account} (tenant {session.TenantId}).");
        var graph = new GraphApi(http, session.AccessToken);

        var (organization, domain) = await ReadOrganizationAsync(graph, ct).ConfigureAwait(false);
        var (graphSpId, roleIds) = await ReadGraphRolesAsync(graph, progress, ct).ConfigureAwait(false);

        progress?.Report("Creating the certificate in Cert:\\CurrentUser\\My…");
        var certificate = TenantCertificates.Create(request.Name, request.AllowCertificateExport);
        string? applicationId = null;
        try
        {
            progress?.Report($"Creating app registration \"{request.AppRegistrationName}\"…");
            var application = await graph.PostAsync("applications", new JsonObject
            {
                ["displayName"] = request.AppRegistrationName.Trim(),
                ["signInAudience"] = "AzureADMyOrg",
                ["notes"] = "Created by IntunePrepTool for uploading Win32 apps to Intune. Authentication by certificate only.",
                ["keyCredentials"] = new JsonArray(KeyCredential(certificate)),
                ["requiredResourceAccess"] = new JsonArray(new JsonObject
                {
                    ["resourceAppId"] = GraphAppId,
                    ["resourceAccess"] = new JsonArray(roleIds.Values.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["type"] = "Role" }).ToArray())
                })
            }, ct).ConfigureAwait(false);
            applicationId = Value(application, "id");
            var clientId = Value(application, "appId");

            progress?.Report("Creating the service principal…");
            var servicePrincipal = await GraphApi.RetryWhileReplicatingAsync(
                () => graph.PostAsync("servicePrincipals", new JsonObject { ["appId"] = clientId }, ct), progress, ct).ConfigureAwait(false);
            var servicePrincipalId = Value(servicePrincipal, "id");

            foreach (var (name, roleId) in roleIds)
            {
                progress?.Report($"Granting admin consent for {name}…");
                await GraphApi.RetryWhileReplicatingAsync(() => graph.PostAsync($"servicePrincipals/{graphSpId}/appRoleAssignedTo", new JsonObject
                {
                    ["principalId"] = servicePrincipalId,
                    ["resourceId"] = graphSpId,
                    ["appRoleId"] = roleId
                }, ct), progress, ct).ConfigureAwait(false);
            }

            progress?.Report("App registration ready.");
            return new Tenant
            {
                Name = request.Name.Trim(),
                TenantId = session.TenantId,
                TenantDomain = domain,
                OrganizationName = organization,
                ClientId = clientId,
                AppRegistrationName = request.AppRegistrationName.Trim(),
                ApplicationObjectId = applicationId,
                CertificateThumbprint = certificate.Thumbprint,
                CertificateExpiresUtc = certificate.NotAfter.ToUniversalTime(),
                CustomPrivacyUrl = string.IsNullOrWhiteSpace(request.CustomPrivacyUrl) ? null : request.CustomPrivacyUrl.Trim(),
                Permissions = roleIds.Keys.ToList()
            };
        }
        catch
        {
            // Leave nothing half-done behind: no orphaned certificate, no app registration without consent.
            TenantCertificates.Delete(certificate.Thumbprint);
            if (applicationId is not null)
            {
                try { await graph.DeleteAsync($"applications/{applicationId}", CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) when (cleanup is GraphException or HttpRequestException)
                {
                    progress?.Report($"The app registration could not be removed again. Delete \"{request.AppRegistrationName}\" in Entra ID.");
                }
            }
            throw;
        }
        finally
        {
            certificate.Dispose();
        }
    }

    /// <summary>
    /// Adds a new certificate to the app registration and keeps the current one (when it is on this PC and
    /// still valid), so uploads keep working. Returns the previous thumbprint.
    /// </summary>
    public async Task<string?> RenewCertificateAsync(Tenant tenant, bool allowExport, IAdminSignIn signIn, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Sign in with an administrator account in the browser window…");
        var session = await signIn.SignInAsync(tenant.TenantId, AdminScopes, ct).ConfigureAwait(false);
        var graph = new GraphApi(http, session.AccessToken);
        var objectId = tenant.ApplicationObjectId;
        if (string.IsNullOrWhiteSpace(objectId))
            objectId = Value(await graph.GetAsync($"applications(appId='{tenant.ClientId}')?$select=id", ct).ConfigureAwait(false), "id");

        progress?.Report("Creating the new certificate…");
        var certificate = TenantCertificates.Create(tenant.Name, allowExport);
        try
        {
            var keys = new JsonArray(KeyCredential(certificate));
            using (var current = TenantCertificates.Find(tenant.CertificateThumbprint))
                if (current is not null && current.NotAfter.ToUniversalTime() > DateTime.UtcNow)
                    keys.Add(KeyCredential(current));

            progress?.Report("Updating the app registration…");
            await graph.PatchAsync($"applications/{objectId}", new JsonObject { ["keyCredentials"] = keys }, ct).ConfigureAwait(false);

            var previous = tenant.CertificateThumbprint;
            tenant.ApplicationObjectId = objectId;
            tenant.CertificateThumbprint = certificate.Thumbprint;
            tenant.CertificateExpiresUtc = certificate.NotAfter.ToUniversalTime();
            progress?.Report("Certificate renewed.");
            return previous;
        }
        catch
        {
            TenantCertificates.Delete(certificate.Thumbprint);
            throw;
        }
        finally
        {
            certificate.Dispose();
        }
    }

    internal static JsonObject KeyCredential(X509Certificate2 certificate) => new()
    {
        ["type"] = "AsymmetricX509Cert",
        ["usage"] = "Verify",
        ["key"] = Convert.ToBase64String(certificate.RawData),
        ["displayName"] = certificate.Subject
    };

    private static async Task<(string? Name, string? Domain)> ReadOrganizationAsync(GraphApi graph, CancellationToken ct)
    {
        try
        {
            var result = await graph.GetAsync("organization?$select=displayName,verifiedDomains", ct).ConfigureAwait(false);
            var organization = result["value"]?.AsArray().FirstOrDefault();
            var domains = organization?["verifiedDomains"]?.AsArray();
            var domain = domains?.FirstOrDefault(d => d?["isDefault"]?.GetValue<bool>() == true)?["name"]?.GetValue<string>()
                         ?? domains?.FirstOrDefault()?["name"]?.GetValue<string>();
            return (organization?["displayName"]?.GetValue<string>(), domain);
        }
        catch (GraphException)
        {
            return (null, null); // information only
        }
    }

    /// <summary>Looks up the app role IDs by name in the tenant's Microsoft Graph service principal.</summary>
    internal static async Task<(string ServicePrincipalId, Dictionary<string, string> RoleIds)> ReadGraphRolesAsync(
        GraphApi graph, IProgress<string>? progress, CancellationToken ct)
    {
        var graphSp = await graph.GetAsync($"servicePrincipals(appId='{GraphAppId}')?$select=id,appRoles", ct).ConfigureAwait(false);
        var roles = graphSp["appRoles"]?.AsArray() ?? [];
        var ids = new Dictionary<string, string>();
        foreach (var name in ApplicationPermissions)
        {
            var role = roles.FirstOrDefault(r => r?["value"]?.GetValue<string>() == name
                && r["allowedMemberTypes"]?.AsArray().Any(t => t?.GetValue<string>() == "Application") == true);
            if (role?["id"]?.GetValue<string>() is { } id) ids[name] = id;
            else progress?.Report($"Permission {name} was not found in this tenant and is skipped.");
        }
        if (!ids.ContainsKey("DeviceManagementApps.ReadWrite.All"))
            throw new InvalidOperationException("The Intune permission DeviceManagementApps.ReadWrite.All is not available in this tenant.");
        return (Value(graphSp, "id"), ids);
    }

    private static string Value(JsonObject json, string name) =>
        json[name]?.GetValue<string>() ?? throw new InvalidDataException($"Microsoft Graph did not return '{name}'.");
}

/// <summary>Result of a connection test with the app registration's certificate.</summary>
public sealed record TenantTestResult(bool Success, string Message, IReadOnlyList<string> Roles);

/// <summary>Signs in as the app registration with its certificate and reads Intune apps.</summary>
public sealed class TenantConnection(HttpClient http)
{
    public async Task<string> AcquireTokenAsync(Tenant tenant, CancellationToken ct)
    {
        using var certificate = TenantCertificates.Find(tenant.CertificateThumbprint)
            ?? throw new InvalidOperationException("The certificate of this tenant is not on this PC (Cert:\\CurrentUser\\My). Import it or renew the certificate.");
        var app = ConfidentialClientApplicationBuilder.Create(tenant.ClientId)
            .WithCertificate(certificate)
            .WithAuthority(AzureCloudInstance.AzurePublic, tenant.TenantId)
            .Build();
        var result = await app.AcquireTokenForClient(["https://graph.microsoft.com/.default"]).ExecuteAsync(ct).ConfigureAwait(false);
        return result.AccessToken;
    }

    /// <param name="attempts">A new app registration can take a minute before the consent is effective.</param>
    public async Task<TenantTestResult> TestAsync(Tenant tenant, IProgress<string>? progress, CancellationToken ct, int attempts = 1)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                progress?.Report("Requesting a token with the certificate…");
                var token = await AcquireTokenAsync(tenant, ct).ConfigureAwait(false);
                var roles = Roles(token);
                progress?.Report("Reading Intune apps…");
                await new GraphApi(http, token).GetAsync("deviceAppManagement/mobileApps?$top=1&$select=id", ct).ConfigureAwait(false);
                return new TenantTestResult(true, "Connected. The app registration can read Intune apps.", roles);
            }
            catch (Exception ex) when (attempt < attempts && ex is GraphException or MsalServiceException)
            {
                progress?.Report($"Not ready yet ({ex.Message.Split('\n')[0]}). Trying again in 10 seconds…");
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is GraphException or MsalException or InvalidOperationException or HttpRequestException)
            {
                return new TenantTestResult(false, ex.Message, []);
            }
        }
    }

    /// <summary>The "roles" claim of an access token (application permissions), for display.</summary>
    public static IReadOnlyList<string> Roles(string accessToken) => Payload(accessToken)?["roles"] is JsonArray roles
        ? roles.OfType<JsonValue>().Select(r => r.TryGetValue<string>(out var text) ? text : string.Empty).Where(r => r.Length > 0).ToList()
        : [];

    /// <summary>A text claim of an access token.</summary>
    public static string? Claim(string accessToken, string name) =>
        Payload(accessToken)?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject? Payload(string accessToken)
    {
        var parts = accessToken.Split('.');
        if (parts.Length < 2) return null;
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        try { return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as JsonObject; }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }
}
