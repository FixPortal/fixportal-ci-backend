using System.Globalization;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Configuration;

/// <summary>
/// G8 and B24 (test audit 2026-11-29): the Container App's probes, ingress and secret wiring and the
/// image's non-root user are deployment facts no other test reads. A probe re-pointed at
/// <c>/api/health</c> restart-loops the app on a revoked token; a secret swapped for a literal ships
/// the key in the template; a deleted <c>USER</c> runs as root. Each fact is parsed per block from the
/// real artefact, and the expected values are derived from the code (route table, Dockerfile) rather
/// than retyped, because the comments beside these lines mention the very same strings and a
/// file-wide substring match would survive a one-sided mutation.
/// </summary>
public class DeploymentPostureTests
{
    private static readonly Regex ProbeEntry = new(
        @"type: '(?<type>[A-Za-z]+)'\s*httpGet: \{\s*path: '(?<path>[^']+)'\s*port: (?<port>\d+)\s*\}",
        RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(5)
    );

    [Theory]
    [InlineData("Startup")]
    [InlineData("Liveness")]
    public void Probe_hits_the_routed_live_endpoint_on_the_port_the_container_listens_on(string probeType)
    {
        var probes = ProbeEntry
            .Matches(Read("deploy", "bicep", "main.bicep"))
            .ToDictionary(m => m.Groups["type"].Value);
        probes.Should().ContainKey(probeType, "the template must declare this probe as its own entry");
        var probe = probes[probeType];

        var livePath = Regex
            .Match(
                Read("src", "FixPortal.Ci.Backend.Api", "Dashboard", "Endpoints", "DashboardEndpoints.cs"),
                "MapGet\\(\\s*\"(?<path>/api/live)\"",
                RegexOptions.ExplicitCapture,
                TimeSpan.FromSeconds(5)
            )
            .Groups["path"];
        livePath.Success.Should().BeTrue("the liveness route must exist in the route table source");
        probe.Groups["path"].Value.Should().Be(livePath.Value);

        var port = DockerfilePort();
        int.Parse(probe.Groups["port"].Value, CultureInfo.InvariantCulture).Should().Be(port);
        IngressTargetPort().Should().Be(port);
    }

    [Fact]
    public void Ingress_refuses_plain_http()
    {
        Regex
            .IsMatch(
                Read("deploy", "bicep", "main.bicep"),
                @"^\s*allowInsecure: false\s*$",
                RegexOptions.Multiline,
                TimeSpan.FromSeconds(5)
            )
            .Should()
            .BeTrue();
    }

    [Theory]
    [InlineData("GitHub__Token", "github-token")]
    [InlineData("Admin__AdminKey", "admin-key")]
    [InlineData("IdeIntegration__ApiKey", "ci-ide-api-key")]
    [InlineData("GitHubApp__PrivateKeyPem", "github-app-private-key")]
    public void Secret_settings_reference_a_declared_secret_and_never_carry_a_literal(string env, string secret)
    {
        var bicep = Read("deploy", "bicep", "main.bicep");

        Regex
            .IsMatch(
                bicep,
                $@"name: '{Regex.Escape(env)}'\s*secretRef: '{Regex.Escape(secret)}'",
                RegexOptions.None,
                TimeSpan.FromSeconds(5)
            )
            .Should()
            .BeTrue($"{env} must be a secretRef to '{secret}', not an inline value");
        Regex
            .IsMatch(
                bicep,
                $@"secrets: concat\(.*?name: '{Regex.Escape(secret)}'\s*value: \w+",
                RegexOptions.Singleline,
                TimeSpan.FromSeconds(5)
            )
            .Should()
            .BeTrue($"'{secret}' must be declared in the secrets block from a parameter");
    }

    [Fact]
    public void App_credentials_differ_by_design_the_secret_needs_the_key_and_the_env_needs_both_halves()
    {
        var bicep = Read("deploy", "bicep", "main.bicep");

        // The secret is declared as soon as the key is supplied (an empty value is rejected by Container
        // Apps); the env entries need the AppId as well, so half-configured looks unconfigured to the app.
        bicep
            .Should()
            .MatchRegex(@"empty\(gitHubAppPrivateKey\) \? \[\] : \[\s*\{\s*name: 'github-app-private-key'")
            .And.MatchRegex(
                @"empty\(gitHubAppId\) \|\| empty\(gitHubAppPrivateKey\) \? \[\] : \[\s*\{\s*name: 'GitHubApp__AppId'"
            );
    }

    // deploy runs on every merge to main, so a repository with no CI_ADMIN_KEY and no ENTRA_* values
    // must still produce a valid template: Container Apps rejects an empty secret, and the app refuses
    // to start on a blank or half-set sign-in.
    [Fact]
    public void A_deployment_with_neither_the_admin_key_nor_sign_in_settings_omits_both()
    {
        var bicep = Read("deploy", "bicep", "main.bicep");

        foreach (var parameter in new[] { "adminKey", "entraTenantId", "entraClientId" })
        {
            bicep.Should().Contain($"param {parameter} string = ''", $"{parameter} must be optional");
        }
        bicep
            .Should()
            .MatchRegex(@"empty\(adminKey\) \? \[\] : \[\s*\{\s*name: 'admin-key'\s*value: adminKey\s*\}\s*\]")
            .And.MatchRegex(
                @"empty\(adminKey\) \? \[\] : \[\s*\{\s*name: 'Admin__AdminKey'\s*secretRef: 'admin-key'\s*\}\s*\]"
            )
            .And.MatchRegex(
                @"empty\(entraTenantId\) \|\| empty\(entraClientId\) \? \[\] : \[\s*"
                    + @"\{\s*name: 'Entra__TenantId'\s*value: entraTenantId\s*\}\s*"
                    + @"\{\s*name: 'Entra__ClientId'\s*value: entraClientId\s*\}\s*\]"
            );
        Regex
            .Count(bicep, "name: '(admin-key|Admin__AdminKey)'", RegexOptions.None, TimeSpan.FromSeconds(5))
            .Should()
            .Be(2, "no second, unconditional declaration may exist");
    }

    [Theory]
    [InlineData("ENTRA_TENANT_ID", "entraTenantId")]
    [InlineData("ENTRA_CLIENT_ID", "entraClientId")]
    public void The_deploy_job_passes_each_sign_in_variable_to_its_own_parameter(string variable, string parameter)
    {
        var workflow = Read(".github", "workflows", "ci.yml");

        workflow.Should().Contain($"{variable}: ${{{{ vars.{variable} }}}}");
        workflow.Should().Contain($"{parameter}=\"${variable}\"");
    }

    // The template drops a half-set pair, so without this check the deploy is green and sign-in is off.
    [Theory]
    [InlineData("ENTRA_TENANT_ID", "ENTRA_CLIENT_ID")]
    [InlineData("ENTRA_CLIENT_ID", "ENTRA_TENANT_ID")]
    public void The_deploy_job_fails_when_only_one_sign_in_variable_is_set(string set, string missing)
    {
        Read(".github", "workflows", "ci.yml")
            .Should()
            .MatchRegex(
                $@"if \[ -n ""\${set}"" \] && \[ -z ""\${missing}"" \]; then\s+"
                    + $@"echo ""{missing} must be set when {set} is set\."" >&2\s+exit 1\s+fi"
            );
    }

    // Compose forwards only the keys it names, so without these lines a value in .env does nothing
    // and nobody can tell why the board offers no sign-in.
    [Theory]
    [InlineData("Entra__TenantId", "ENTRA_TENANT_ID")]
    [InlineData("Entra__ClientId", "ENTRA_CLIENT_ID")]
    public void Compose_forwards_each_sign_in_variable_and_defaults_it_to_empty(string setting, string variable)
    {
        Read("docker-compose.yml").Should().MatchRegex($@"(?m)^      {setting}: \$\{{{variable}:-\}}\r?$");
    }

    [Fact]
    public void Image_carries_a_digest_pinned_board_in_its_web_root()
    {
        var dockerfile = Read("Dockerfile");

        dockerfile
            .Should()
            .MatchRegex(
                @"(?m)^FROM --platform=linux/amd64 ghcr\.io/fixportal/fixportal-ci-frontend:latest@sha256:[0-9a-f]{64} AS ui\r?$"
            )
            .And.MatchRegex(@"(?m)^COPY --from=ui /usr/share/nginx/html \./wwwroot\r?$");
        Read(".github", "workflows", "ci.yml")
            .Should()
            .Contain("test -s /app/wwwroot/index.html;")
            .And.MatchRegex(
                @"grep -rqF api/dashboard/auth /app/wwwroot/assets \|\| \{ echo ""::error::[^""]+""; exit 1; \};",
                "a board that cannot sign anyone in must not be published"
            );
    }

    // G21: ExposePrivateToGuests makes the anonymous snapshot return private repositories. The compose
    // file explains how to opt in locally, but it must never set the key itself.
    [Fact]
    public void Compose_never_sets_the_private_repository_exposure_switch()
    {
        var active = Read("docker-compose.yml")
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith('#'))
            .Where(line => line.Contains("ExposePrivateToGuests", StringComparison.Ordinal));

        active.Should().BeEmpty();
    }

    [Fact]
    public void Image_runs_as_the_non_root_user_and_owns_its_data_directory()
    {
        var lines = Read("Dockerfile").Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        lines
            .Last(l => l.StartsWith("USER ", StringComparison.Ordinal))
            .Should()
            .Be("USER $APP_UID", "the final USER instruction must select the non-root user");
        lines
            .Should()
            .Contain(
                "RUN mkdir -p /app/data && chown -R $APP_UID:0 /app/data",
                "the snapshot directory must be app-owned"
            );
        lines
            .FindLastIndex(l => l.StartsWith("USER ", StringComparison.Ordinal))
            .Should()
            .BeGreaterThan(
                lines.FindLastIndex(l => l.StartsWith("FROM ", StringComparison.Ordinal)),
                "USER must belong to the final stage"
            );
        lines
            .FindLastIndex(l => l.StartsWith("USER ", StringComparison.Ordinal))
            .Should()
            .BeLessThan(
                lines.FindLastIndex(l => l.StartsWith("ENTRYPOINT ", StringComparison.Ordinal)),
                "USER must precede ENTRYPOINT"
            );
    }

    private static int DockerfilePort() =>
        int.Parse(
            Regex
                .Match(
                    Read("Dockerfile"),
                    @"^ENV ASPNETCORE_HTTP_PORTS=(?<port>\d+)\s*$",
                    RegexOptions.Multiline | RegexOptions.ExplicitCapture,
                    TimeSpan.FromSeconds(5)
                )
                .Groups["port"]
                .Value,
            CultureInfo.InvariantCulture
        );

    private static int IngressTargetPort() =>
        int.Parse(
            Regex
                .Match(
                    Read("deploy", "bicep", "main.bicep"),
                    @"targetPort: (?<port>\d+)",
                    RegexOptions.ExplicitCapture,
                    TimeSpan.FromSeconds(5)
                )
                .Groups["port"]
                .Value,
            CultureInfo.InvariantCulture
        );

    private static string Read(params string[] relative) =>
        File.ReadAllText(Path.Join([BicepEnvironmentBindingTests.RepoRoot(), .. relative]));
}
