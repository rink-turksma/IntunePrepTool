using System.Net;
using System.Text;
using IntunePrepTool.Core.Tenants;
using Microsoft.Identity.Client;

namespace IntunePrepTool.Core.Tests;

/// <summary>Adding an app registration of another PC. Nothing here reaches a real tenant.</summary>
public sealed class ExistingTenantTests : IDisposable
{
    private const string TenantId = "11111111-2222-3333-4444-555555555555";
    private const string ClientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Password = "a long password";
    private readonly string _root = Directory.CreateTempSubdirectory("ipt-existing-").FullName;
    private readonly string _pfx;
    private readonly string _thumbprint;
    private readonly FakeGraph _graph = new();

    public ExistingTenantTests()
    {
        _pfx = Path.Combine(_root, "IntunePrepTool Contoso.pfx");
        using var certificate = TenantCertificates.Create("Contoso", exportable: true);
        _thumbprint = certificate.Thumbprint;
        TenantCertificates.ExportPfx(_thumbprint, _pfx, Password);
        TenantCertificates.Delete(_thumbprint); // the other PC
    }

    public void Dispose()
    {
        TenantCertificates.Delete(_thumbprint);
        Directory.Delete(_root, true);
    }

    private ExistingTenantRequest Request(string password = Password, string tenant = TenantId) => new(" Contoso ", tenant, ClientId, _pfx, password, "");

    private static string Token(string roles) =>
        "x." + Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"tid":"{{TenantId}}","roles":[{{roles}}]}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    private ExistingTenantImport Import(Func<Tenant, string>? token = null) =>
        new(new HttpClient(_graph), (tenant, _) => Task.FromResult((token ?? (_ => Token("\"DeviceManagementApps.ReadWrite.All\"")))(tenant)));

    private bool Stored()
    {
        using var certificate = TenantCertificates.Find(_thumbprint);
        return certificate is not null;
    }

    [Fact]
    public async Task The_certificate_is_imported_and_the_tenant_is_filled_from_the_token()
    {
        TenantDetails.Write(new Tenant { Name = "Contoso", TenantId = TenantId, ClientId = ClientId, AppRegistrationName = "IntunePrepTool upload", OrganizationName = "Contoso B.V." }, _pfx);
        string? seen = null;
        var (tenant, warning) = await Import(t =>
        {
            Assert.True(Stored()); // signing in needs it
            seen = t.TenantId;
            return Token("\"DeviceManagementApps.ReadWrite.All\",\"Group.Read.All\"");
        }).AddAsync(Request(tenant: "contoso.onmicrosoft.com"), null, default);

        Assert.Null(warning);
        Assert.Equal("contoso.onmicrosoft.com", seen);
        Assert.Equal((TenantId, ClientId, "Contoso"), (tenant.TenantId, tenant.ClientId, tenant.Name));
        Assert.Equal(("IntunePrepTool upload", "Contoso B.V."), (tenant.AppRegistrationName, tenant.OrganizationName));
        Assert.Equal(["DeviceManagementApps.ReadWrite.All", "Group.Read.All"], tenant.Permissions);
        Assert.Equal(["DeviceManagementConfiguration.Read.All"], TenantProvisioner.MissingPermissions(tenant));
        Assert.Equal(_thumbprint, tenant.CertificateThumbprint);
        Assert.NotNull(tenant.LastTestedUtc);
        Assert.True(Stored());
        Assert.Equal(HttpMethod.Get, Assert.Single(_graph.Requests).Method); // reads only
    }

    [Fact]
    public async Task A_registration_without_Intune_permission_is_added_with_a_warning()
    {
        _graph.Respond = (_, _, _) => (HttpStatusCode.Forbidden, """{"error":{"code":"Forbidden","message":"Not authorized"}}""");
        var (tenant, warning) = await Import(_ => Token("")).AddAsync(Request(), null, default);
        Assert.Contains("Not authorized", warning);
        Assert.Null(tenant.LastTestedUtc);
        Assert.Empty(tenant.Permissions);
        Assert.True(Stored());
    }

    [Theory]
    [InlineData("AADSTS700027: Client assertion contains an invalid signature.", "does not belong to the app registration")]
    [InlineData("AADSTS700016: Application was not found in the directory.", "no app registration with this client ID")]
    [InlineData("AADSTS90002: Tenant not found.", "This tenant was not found")]
    public async Task A_refused_sign_in_leaves_no_certificate_behind(string message, string expected)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Import(_ => throw new MsalServiceException("invalid_client", message)).AddAsync(Request(), null, default));
        Assert.Contains(expected, error.Message);
        Assert.False(Stored());
    }

    [Fact]
    public async Task A_certificate_that_was_there_already_stays_after_a_failure()
    {
        TenantCertificates.ImportPfx(_pfx, Password);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Import(_ => throw new OperationCanceledException()).AddAsync(Request(), null, default));
        Assert.True(Stored());
    }

    [Fact]
    public async Task A_wrong_password_is_reported_as_such()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Import().AddAsync(Request("wrong"), null, default));
        Assert.Contains("password", error.Message);
        Assert.False(Stored());
        Assert.Empty(_graph.Requests);
    }

    [Fact]
    public void Input_is_checked_before_anything_happens()
    {
        Assert.Empty(Request().Validate([]));
        Assert.Empty(Request(tenant: "contoso.onmicrosoft.com").Validate([]));
        Assert.Equal(4, new ExistingTenantRequest("", "contoso", "x", Path.Combine(_root, "none.pfx"), "", null).Validate([]).Count);
        Assert.Contains("already used by \"Other\"", Assert.Single(Request().Validate([new Tenant { Name = "Other", ClientId = ClientId.ToUpperInvariant() }])));
    }

    [Fact]
    public void The_details_file_holds_no_certificate_data_and_a_damaged_one_is_ignored()
    {
        Assert.Null(TenantDetails.Read(_pfx));
        TenantDetails.Write(new Tenant { Name = "Contoso", TenantId = TenantId, ClientId = ClientId, CertificateThumbprint = _thumbprint }, _pfx);
        var file = TenantDetails.PathFor(_pfx);
        Assert.DoesNotContain(_thumbprint, File.ReadAllText(file));
        Assert.Equal(ClientId, TenantDetails.Read(_pfx)!.ClientId);
        File.WriteAllText(file, "{");
        Assert.Null(TenantDetails.Read(_pfx));
    }
}
