using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Dashboard.Services;
using FixPortal.Ci.Backend.Api.Integrations.GitHub;
using FixPortal.Ci.Backend.Api.Tests.Hosting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Api;

/// <summary>
/// Microsoft sign-in on the two admin routes. Tokens are signed with a key made here, and the
/// bearer handler is given that key directly, so no test contacts Microsoft.
/// </summary>
public sealed class EntraAdminTests : IDisposable
{
    private const string TenantId = "11111111-1111-1111-1111-111111111111";
    private const string OtherTenantId = "22222222-2222-2222-2222-222222222222";
    private const string ClientId = "33333333-3333-3333-3333-333333333333";
    private const string OtherClientId = "44444444-4444-4444-4444-444444444444";
    private const string IdeKey = "ide-integration-key-012345678901234";
    private const string AdminSnapshotPath = "/api/dashboard/snapshot/admin";

    private static readonly RsaSecurityKey SigningKey = CreateKey();

    // Same key id as the trusted key, so only the signature itself can tell them apart.
    private static readonly RsaSecurityKey ForeignKey = CreateKey();

    private readonly DashboardEndpointTests.MergeHandler _gitHub = new(
        HttpStatusCode.OK,
        """{"merged":true,"sha":"abc123"}"""
    );
    private readonly List<CiHost> _hosts = [];

    public enum Token
    {
        None,
        CiAdmin,
        NoRole,
        WrongCaseRole,
        NoScope,
        LongerScope,
        WrongCaseScope,
        SeveralScopes,
        WrongAudience,
        WrongIssuer,
        Expired,
        ForeignSignature,
        Unsigned,
        Garbage,
    }

    public void Dispose()
    {
        _hosts.ForEach(host => host.Dispose());
        _gitHub.Dispose();
    }

    [Theory]
    [InlineData(Token.CiAdmin, HttpStatusCode.OK)]
    [InlineData(Token.None, HttpStatusCode.Unauthorized)]
    [InlineData(Token.NoRole, HttpStatusCode.Unauthorized)]
    [InlineData(Token.WrongCaseRole, HttpStatusCode.Unauthorized)]
    [InlineData(Token.SeveralScopes, HttpStatusCode.OK)]
    [InlineData(Token.NoScope, HttpStatusCode.Unauthorized)]
    [InlineData(Token.LongerScope, HttpStatusCode.Unauthorized)]
    [InlineData(Token.WrongCaseScope, HttpStatusCode.Unauthorized)]
    [InlineData(Token.WrongAudience, HttpStatusCode.Unauthorized)]
    [InlineData(Token.WrongIssuer, HttpStatusCode.Unauthorized)]
    [InlineData(Token.Expired, HttpStatusCode.Unauthorized)]
    [InlineData(Token.ForeignSignature, HttpStatusCode.Unauthorized)]
    [InlineData(Token.Unsigned, HttpStatusCode.Unauthorized)]
    [InlineData(Token.Garbage, HttpStatusCode.Unauthorized)]
    public async Task Only_a_valid_CiAdmin_token_reaches_the_private_snapshot_and_the_merge(
        Token token,
        HttpStatusCode expected
    )
    {
        var client = CreateClient();

        await AssertAdminRoutesAsync(client, token, adminKey: null, expected);
    }

    // The expired row is a browser whose sign-in has lapsed: the bad token must not cancel the key.
    [Theory]
    [InlineData(Token.None)]
    [InlineData(Token.Expired)]
    public async Task The_admin_key_still_works_while_sign_in_is_configured(Token token)
    {
        var client = CreateClient();

        await AssertAdminRoutesAsync(client, token, DashboardEndpointTests.AdminKey, HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_CiAdmin_token_is_refused_while_sign_in_is_not_configured()
    {
        var client = CreateClient(signIn: false);

        await AssertAdminRoutesAsync(client, Token.CiAdmin, adminKey: null, HttpStatusCode.Unauthorized);
    }

    // What a deployment with no CI_ADMIN_KEY and no ENTRA_* variables runs as.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(DashboardEndpointTests.AdminKey)]
    public async Task With_neither_the_key_nor_sign_in_configured_the_admin_routes_refuse_everyone(string? presentedKey)
    {
        var client = CreateClient(signIn: false, adminKey: "");

        await AssertAdminRoutesAsync(client, Token.CiAdmin, presentedKey, HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(Token.CiAdmin)]
    [InlineData(Token.None)]
    public async Task Admin_responses_are_never_cached_and_vary_on_both_credentials(Token token)
    {
        var client = CreateClient();
        using var snapshotRequest = new HttpRequestMessage(HttpMethod.Get, AdminSnapshotPath);
        using var mergeRequest = DashboardEndpointTests.CreateMergeRequest("public-repo", 42, adminKey: null);

        foreach (var request in new[] { snapshotRequest, mergeRequest })
        {
            using var response = await SendAsync(client, request, token);

            response.Headers.CacheControl!.Private.Should().BeTrue();
            response.Headers.CacheControl.NoStore.Should().BeTrue();
            response.Headers.Vary.Should().BeEquivalentTo("X-Admin-Key", "Authorization");
        }
    }

    [Theory]
    [InlineData(Token.CiAdmin)]
    [InlineData(Token.Expired)]
    [InlineData(Token.Garbage)]
    public async Task Public_and_IDE_routes_answer_the_same_with_and_without_a_token(Token token)
    {
        var client = CreateClient();

        foreach (var path in new[] { "/api/dashboard/snapshot", "/api/health", "/api/dashboard/auth" })
        {
            var anonymous = await ReadAsync(client, path, Token.None);
            anonymous.Status.Should().Be(HttpStatusCode.OK);
            anonymous.Body.Should().NotContain("private-repo");
            (await ReadAsync(client, path, token)).Should().Be(anonymous);
        }

        const string idePath = "/api/ide/v1/snapshot";
        (await ReadAsync(client, idePath, token)).Status.Should().Be(HttpStatusCode.Unauthorized);
        var withKey = await ReadAsync(client, idePath, Token.None, IdeKey);
        withKey.Status.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(client, idePath, token, IdeKey)).Should().Be(withKey);
    }

    [Fact]
    public async Task An_unreachable_Microsoft_refuses_tokens_without_breaking_public_routes_or_the_key()
    {
        var client = CreateClient(microsoftReachable: false);

        (await ReadAsync(client, "/api/dashboard/snapshot", Token.CiAdmin)).Status.Should().Be(HttpStatusCode.OK);
        await AssertAdminRoutesAsync(client, Token.CiAdmin, adminKey: null, HttpStatusCode.Unauthorized);
        await AssertAdminRoutesAsync(client, Token.CiAdmin, DashboardEndpointTests.AdminKey, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Auth_settings_name_the_directory_client_and_scope_when_configured()
    {
        var client = CreateClient();

        var (status, body) = await ReadAsync(client, "/api/dashboard/auth", Token.None);

        status.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(body);
        json.RootElement.EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString())
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>
                {
                    ["tenantId"] = TenantId,
                    ["clientId"] = ClientId,
                    ["scope"] = $"api://{ClientId}/access_as_user",
                }
            );
    }

    // Compose passes both settings as empty strings when .env does not set them. That must mean
    // sign-in is off, and the host must still start.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Unset_or_empty_settings_turn_sign_in_off_and_the_host_still_starts(string? value)
    {
        using var host = new CiHost(value, value, adminKey: "", _gitHub, microsoftReachable: true);
        var client = host.CreateClient();

        (await ReadAsync(client, "/api/dashboard/auth", Token.None)).Should().Be((HttpStatusCode.NoContent, ""));
        (await ReadAsync(client, "/api/dashboard/snapshot", Token.CiAdmin)).Status.Should().Be(HttpStatusCode.OK);
    }

    // The other tests hand the handler its signing key, so only this one sees where the real keys
    // would be fetched from.
    [Fact]
    public void Signing_keys_come_from_the_configured_directory()
    {
        var host = CreateHost();

        var options = host
            .Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        options.Authority.Should().Be($"https://login.microsoftonline.com/{TenantId}/v2.0");
        options.RequireHttpsMetadata.Should().BeTrue();
    }

    [Theory]
    [InlineData(TenantId, "", "*both*")]
    [InlineData("", ClientId, "*both*")]
    [InlineData("common", ClientId, "*GUID*")]
    [InlineData(TenantId, "my-client", "*GUID*")]
    [InlineData(" " + TenantId, ClientId, "*GUID*")]
    [InlineData(TenantId, "{" + ClientId + "}", "*GUID*")]
    [InlineData("AAAAAAAA-1111-1111-1111-111111111111", ClientId, "*GUID*")]
    public void Incomplete_or_malformed_sign_in_settings_are_rejected_at_startup(
        string tenantId,
        string clientId,
        string expectedMessage
    )
    {
        var act = () =>
        {
            using var host = new CiHost(tenantId, clientId, adminKey: "", _gitHub, microsoftReachable: true);
            using var client = host.CreateClient();
        };

        act.Should().Throw<OptionsValidationException>().WithMessage(expectedMessage);
    }

    private async Task AssertAdminRoutesAsync(HttpClient client, Token token, string? adminKey, HttpStatusCode expected)
    {
        var callsBefore = _gitHub.RequestCount;
        using var snapshotRequest = new HttpRequestMessage(HttpMethod.Get, AdminSnapshotPath);
        if (adminKey is not null)
        {
            snapshotRequest.Headers.Add("X-Admin-Key", adminKey);
        }
        using var snapshot = await SendAsync(client, snapshotRequest, token);
        using var mergeRequest = DashboardEndpointTests.CreateMergeRequest("private-repo", 42, adminKey);
        using var merge = await SendAsync(client, mergeRequest, token);

        snapshot.StatusCode.Should().Be(expected);
        merge.StatusCode.Should().Be(expected);
        var allowed = expected == HttpStatusCode.OK;
        var body = await snapshot.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Contains("private-repo", StringComparison.Ordinal).Should().Be(allowed);
        (_gitHub.RequestCount - callsBefore).Should().Be(allowed ? 1 : 0);
    }

    private static async Task<(HttpStatusCode Status, string Body)> ReadAsync(
        HttpClient client,
        string path,
        Token token,
        string? ideKey = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (ideKey is not null)
        {
            request.Headers.Add("X-CI-IDE-Key", ideKey);
        }
        using var response = await SendAsync(client, request, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, Token token)
    {
        if (token != Token.None)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Create(token));
        }
        return client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string Create(Token token)
    {
        if (token == Token.Garbage)
        {
            return "not-a-token";
        }

        var claims = new Dictionary<string, object>();
        // What an ID token for the same application looks like: the role, and no scope.
        if (token != Token.NoScope)
        {
            claims["scp"] = token switch
            {
                Token.LongerScope => "access_as_user_readonly",
                Token.WrongCaseScope => "Access_As_User",
                Token.SeveralScopes => "other access_as_user",
                _ => "access_as_user",
            };
        }
        if (token != Token.NoRole)
        {
            claims["roles"] = new[] { token == Token.WrongCaseRole ? "ciadmin" : "CiAdmin" };
        }
        var key = token == Token.ForeignSignature ? ForeignKey : SigningKey;
        var issuedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = Issuer(token == Token.WrongIssuer ? OtherTenantId : TenantId),
                Audience = token == Token.WrongAudience ? OtherClientId : ClientId,
                IssuedAt = issuedAt,
                NotBefore = issuedAt,
                Expires = token == Token.Expired ? issuedAt.AddHours(1) : issuedAt.AddYears(80),
                Claims = claims,
                SigningCredentials =
                    token == Token.Unsigned ? null : new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            }
        );
    }

    private static string Issuer(string tenantId) => $"https://login.microsoftonline.com/{tenantId}/v2.0";

    private static RsaSecurityKey CreateKey() => new(RSA.Create(2048)) { KeyId = "test-key" };

    private HttpClient CreateClient(
        bool signIn = true,
        string adminKey = DashboardEndpointTests.AdminKey,
        bool microsoftReachable = true
    ) => CreateHost(signIn, adminKey, microsoftReachable).CreateClient();

    private CiHost CreateHost(
        bool signIn = true,
        string adminKey = DashboardEndpointTests.AdminKey,
        bool microsoftReachable = true
    )
    {
        var host = new CiHost(signIn ? TenantId : "", signIn ? ClientId : "", adminKey, _gitHub, microsoftReachable);
        _hosts.Add(host);
        return host;
    }

    private sealed class CiHost(
        string? tenantId,
        string? clientId,
        string adminKey,
        HttpMessageHandler gitHub,
        bool microsoftReachable
    ) : CiWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _ = builder.UseSetting("GitHub:Token", "test-token");
            _ = builder.UseSetting("Admin:AdminKey", adminKey);
            _ = builder.UseSetting("IdeIntegration:ApiKey", IdeKey);
            _ = builder.UseSetting("Entra:TenantId", tenantId);
            _ = builder.UseSetting("Entra:ClientId", clientId);
            _ = builder.ConfigureServices(services =>
            {
                _ = services.RemoveAll<IHostedService>();
                _ = services.RemoveAll<DashboardSnapshotState>();
                var state = new DashboardSnapshotState();
                var seed = DashboardEndpointTests.SnapshotWithPrivateRepo();
                state.Update(seed, DashboardSnapshotState.ComputePublicSnapshot(seed, seed.PublicCiTrend));
                _ = services.AddSingleton(state);
                _ = services.AddHttpClient<GitHubOrgClient>().ConfigurePrimaryHttpMessageHandler(() => gitHub);
                _ = services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, UseLocalKeys);
            });
        }

        private void UseLocalKeys(JwtBearerOptions options)
        {
            if (microsoftReachable)
            {
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer(tenantId!),
                    SigningKeys = { SigningKey },
                };
                return;
            }

            options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                "https://login.example.test/.well-known/openid-configuration",
                new OpenIdConnectConfigurationRetriever(),
                new UnreachableDocuments()
            );
        }
    }

    private sealed class UnreachableDocuments : IDocumentRetriever
    {
        public Task<string> GetDocumentAsync(string address, CancellationToken cancel) =>
            Task.FromException<string>(new IOException("unreachable"));
    }
}
