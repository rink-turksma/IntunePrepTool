using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using IntunePrepTool.Core.Tenants;

namespace IntunePrepTool.Core.Tests;

/// <summary>Fake Microsoft Graph: records requests and answers by method and path.</summary>
internal sealed class FakeGraph : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, JsonObject? Body)> Requests { get; } = [];
    public Func<HttpMethod, string, JsonObject?, (HttpStatusCode, string)> Respond { get; set; } = (_, _, _) => (HttpStatusCode.OK, "{}");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.PathAndQuery.Replace("/v1.0/", string.Empty);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
        Requests.Add((request.Method, Uri.UnescapeDataString(path), body));
        var (status, json) = Respond(request.Method, Uri.UnescapeDataString(path), body);
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

internal sealed class FakeSignIn : IAdminSignIn
{
    public string? Tenant { get; private set; }
    public IReadOnlyList<string> Scopes { get; private set; } = [];

    public Task<AdminSession> SignInAsync(string? tenant, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        Tenant = tenant;
        Scopes = scopes;
        return Task.FromResult(new AdminSession("admin-token", "11111111-2222-3333-4444-555555555555", "admin@contoso.onmicrosoft.com"));
    }
}

public sealed class TenantTests : IDisposable
{
    private const string AppsRole = "78145de6-330d-4800-a6ce-494ff2d33d07";
    private const string GroupRole = "5b567255-7703-4780-807c-7be8301ae99b";
    private const string ConfigRole = "dc377aa6-52d8-4e23-b271-2a7ae04cedf3";
    private readonly List<string> _thumbprints = [];
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"tenants-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        foreach (var thumbprint in _thumbprints) TenantCertificates.Delete(thumbprint);
        File.Delete(_file);
    }

    private static (HttpStatusCode, string) Graph(HttpMethod method, string path, JsonObject? body) => (method.Method, path) switch
    {
        ("GET", var p) when p.StartsWith("organization") =>
            (HttpStatusCode.OK, """{"value":[{"displayName":"Contoso","verifiedDomains":[{"name":"contoso.nl","isDefault":false},{"name":"contoso.onmicrosoft.com","isDefault":true}]}]}"""),
        ("GET", var p) when p.StartsWith("servicePrincipals(appId='00000003") =>
            (HttpStatusCode.OK, $$"""{"id":"graph-sp","appRoles":[{"id":"{{AppsRole}}","value":"DeviceManagementApps.ReadWrite.All","allowedMemberTypes":["Application"]},{"id":"delegated-only","value":"Group.Read.All","allowedMemberTypes":["User"]},{"id":"{{GroupRole}}","value":"Group.Read.All","allowedMemberTypes":["Application"]},{"id":"{{ConfigRole}}","value":"DeviceManagementConfiguration.Read.All","allowedMemberTypes":["Application"]}]}"""),
        ("POST", "applications") => (HttpStatusCode.Created, """{"id":"app-object","appId":"client-id"}"""),
        ("POST", "servicePrincipals") => (HttpStatusCode.Created, """{"id":"new-sp"}"""),
        ("POST", "servicePrincipals/graph-sp/appRoleAssignedTo") => (HttpStatusCode.Created, "{}"),
        _ => (HttpStatusCode.OK, "{}")
    };

    [Fact]
    public async Task Add_tenant_creates_certificate_app_registration_and_admin_consent()
    {
        var graph = new FakeGraph { Respond = Graph };
        var signIn = new FakeSignIn();
        var tenant = await new TenantProvisioner(new HttpClient(graph)).CreateAsync(
            new TenantRequest("Contoso", "IntunePrepTool", "contoso.onmicrosoft.com", "https://contoso.nl/privacy", false), signIn, null, CancellationToken.None);
        _thumbprints.Add(tenant.CertificateThumbprint);

        Assert.Equal("contoso.onmicrosoft.com", signIn.Tenant);
        Assert.Contains("AppRoleAssignment.ReadWrite.All", signIn.Scopes);
        Assert.Equal(("11111111-2222-3333-4444-555555555555", "client-id", "app-object"), (tenant.TenantId, tenant.ClientId, tenant.ApplicationObjectId));
        Assert.Equal(("Contoso", "contoso.onmicrosoft.com"), (tenant.OrganizationName, tenant.TenantDomain));
        Assert.Equal(["DeviceManagementApps.ReadWrite.All", "Group.Read.All", "DeviceManagementConfiguration.Read.All"], tenant.Permissions);

        using var certificate = TenantCertificates.Find(tenant.CertificateThumbprint);
        Assert.NotNull(certificate);
        Assert.True(certificate.HasPrivateKey);
        Assert.Equal(CertificateState.Valid, TenantCertificates.State(tenant));

        var application = graph.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "applications").Body!;
        Assert.Equal("AzureADMyOrg", application["signInAudience"]!.GetValue<string>());
        var key = application["keyCredentials"]![0]!;
        Assert.Equal(Convert.ToBase64String(certificate.RawData), key["key"]!.GetValue<string>());
        Assert.Equal("AsymmetricX509Cert", key["type"]!.GetValue<string>());
        Assert.DoesNotContain("passwordCredentials", application.ToJsonString());
        var access = application["requiredResourceAccess"]![0]!["resourceAccess"]!.AsArray().Select(a => a!["id"]!.GetValue<string>());
        Assert.Equal([AppsRole, GroupRole, ConfigRole], access);

        var consents = graph.Requests.Where(r => r.Path == "servicePrincipals/graph-sp/appRoleAssignedTo").Select(r => r.Body!).ToList();
        Assert.Equal([AppsRole, GroupRole, ConfigRole], consents.Select(c => c["appRoleId"]!.GetValue<string>()));
        Assert.All(consents, c => Assert.Equal("new-sp", c["principalId"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Update_permissions_adds_only_the_missing_permission_and_consent()
    {
        var graph = new FakeGraph
        {
            Respond = (method, path, body) => (method.Method, path) switch
            {
                ("GET", var p) when p.StartsWith("applications(appId='client-id')") =>
                    (HttpStatusCode.OK, $$"""{"id":"app-object","requiredResourceAccess":[{"resourceAppId":"00000003-0000-0000-c000-000000000000","resourceAccess":[{"id":"{{AppsRole}}","type":"Role"},{"id":"{{GroupRole}}","type":"Role"}]}]}"""),
                ("GET", var p) when p.StartsWith("servicePrincipals(appId='client-id')") => (HttpStatusCode.OK, """{"id":"app-sp"}"""),
                ("GET", "servicePrincipals/app-sp/appRoleAssignments") =>
                    (HttpStatusCode.OK, $$"""{"value":[{"resourceId":"graph-sp","appRoleId":"{{AppsRole}}"},{"resourceId":"graph-sp","appRoleId":"{{GroupRole}}"}]}"""),
                _ => Graph(method, path, body)
            }
        };
        var tenant = new Tenant { Name = "Contoso", TenantId = "tid", ClientId = "client-id", Permissions = ["DeviceManagementApps.ReadWrite.All", "Group.Read.All"] };
        Assert.Equal(["DeviceManagementConfiguration.Read.All"], TenantProvisioner.MissingPermissions(tenant));

        var added = await new TenantProvisioner(new HttpClient(graph)).UpdatePermissionsAsync(tenant, new FakeSignIn(), null, CancellationToken.None);

        Assert.Equal(["DeviceManagementConfiguration.Read.All"], added);
        var patch = graph.Requests.Single(r => r.Method == HttpMethod.Patch && r.Path == "applications/app-object").Body!;
        Assert.Equal([AppsRole, GroupRole, ConfigRole], patch["requiredResourceAccess"]![0]!["resourceAccess"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()));
        var consent = graph.Requests.Single(r => r.Path == "servicePrincipals/graph-sp/appRoleAssignedTo").Body!;
        Assert.Equal((ConfigRole, "app-sp"), (consent["appRoleId"]!.GetValue<string>(), consent["principalId"]!.GetValue<string>()));
        Assert.Empty(TenantProvisioner.MissingPermissions(tenant));
    }

    [Fact]
    public async Task Failed_consent_removes_the_certificate_and_the_app_registration()
    {
        var graph = new FakeGraph
        {
            Respond = (method, path, body) => path.EndsWith("appRoleAssignedTo")
                ? (HttpStatusCode.Forbidden, """{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges"}}""")
                : Graph(method, path, body)
        };
        using var before = new System.Security.Cryptography.X509Certificates.X509Store(
            System.Security.Cryptography.X509Certificates.StoreName.My, System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        before.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite);
        var count = before.Certificates.Count;

        var error = await Assert.ThrowsAsync<GraphException>(() => new TenantProvisioner(new HttpClient(graph)).CreateAsync(
            new TenantRequest("Contoso", "IntunePrepTool", null, null, false), new FakeSignIn(), null, CancellationToken.None));

        Assert.Contains("Insufficient privileges", error.Message);
        Assert.Contains(graph.Requests, r => r.Method == HttpMethod.Delete && r.Path == "applications/app-object");
        using var after = new System.Security.Cryptography.X509Certificates.X509Store(
            System.Security.Cryptography.X509Certificates.StoreName.My, System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
        after.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
        Assert.Equal(count, after.Certificates.Count);
    }

    [Fact]
    public async Task Renew_adds_a_new_certificate_and_keeps_the_current_one()
    {
        var graph = new FakeGraph { Respond = Graph };
        var tenant = await new TenantProvisioner(new HttpClient(graph)).CreateAsync(
            new TenantRequest("Contoso", "IntunePrepTool", null, null, false), new FakeSignIn(), null, CancellationToken.None);
        _thumbprints.Add(tenant.CertificateThumbprint);

        var previous = await new TenantProvisioner(new HttpClient(graph)).RenewCertificateAsync(tenant, false, new FakeSignIn(), null, CancellationToken.None);
        _thumbprints.Add(tenant.CertificateThumbprint);

        Assert.NotEqual(previous, tenant.CertificateThumbprint);
        var patch = graph.Requests.Single(r => r.Method == HttpMethod.Patch).Body!;
        Assert.Equal(2, patch["keyCredentials"]!.AsArray().Count);
        Assert.NotNull(TenantCertificates.Find(tenant.CertificateThumbprint));
    }

    [Fact]
    public void Repository_validation_and_certificate_states()
    {
        var repository = new JsonTenantRepository(_file);
        repository.Save(new Tenant { Name = "Contoso", TenantId = "t", ClientId = "c" });
        repository.Save(new Tenant { Name = "Contoso Ltd", TenantId = "t" }, originalName: "Contoso");
        Assert.Equal("Contoso Ltd", Assert.Single(repository.GetAll()).Name);

        var duplicate = new Tenant { Name = "contoso ltd", CustomPrivacyUrl = "contoso.nl/privacy" };
        var errors = duplicate.Validate(repository.GetAll(), null);
        Assert.Equal(2, errors.Count);
        Assert.DoesNotContain(duplicate.Validate(repository.GetAll(), "Contoso Ltd"), e => e.Contains("already exists"));

        var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(CertificateState.Expired, TenantCertificates.State(now, now));
        Assert.Equal(CertificateState.ExpiresSoon, TenantCertificates.State(now.AddDays(10), now));
        Assert.Equal(CertificateState.Valid, TenantCertificates.State(now.AddDays(90), now));
        Assert.Equal(CertificateState.Missing, TenantCertificates.State(new Tenant { CertificateThumbprint = "00" }));
    }

    [Fact]
    public void Token_roles_are_read_from_the_access_token()
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = $"{Part("{\"alg\":\"none\"}")}.{Part("{\"roles\":[\"DeviceManagementApps.ReadWrite.All\",\"Group.Read.All\"]}")}.sig";
        Assert.Equal(["DeviceManagementApps.ReadWrite.All", "Group.Read.All"], TenantConnection.Roles(token));
        Assert.Empty(TenantConnection.Roles("not-a-token"));
    }
}
