using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Tests.Configuration;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Infrastructure;

public class ContainerBuildConfigurationTests
{
    private static readonly string RepositoryRoot = BicepEnvironmentBindingTests.RepoRoot();

    [Fact]
    public void Public_build_does_not_require_private_package_credentials()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot, ".github", "workflows", "ci.yml"));
        var dockerfile = File.ReadAllText(Path.Combine(RepositoryRoot, "Dockerfile"));
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot, "docker-compose.yml"));
        var nuget = File.ReadAllText(Path.Combine(RepositoryRoot, "nuget.config"));

        // An emptied or missing-content file would pass every NotContain below.
        _ = workflow.Should().Contain("dotnet");
        _ = dockerfile.Should().Contain("FROM");
        _ = compose.Should().Contain("services");
        _ = nuget.Should().Contain("<packageSources");

        _ = workflow.Should().NotContain("github-packages-token");
        _ = workflow.Should().NotContain("GITHUB_PACKAGES_TOKEN");
        _ = dockerfile.Should().NotContain("github-packages-token");
        _ = dockerfile.Should().NotContain("GITHUB_PACKAGES_TOKEN");
        _ = compose.Should().NotContain("github-packages-token");
        _ = compose.Should().NotContain("GITHUB_PACKAGES_TOKEN");

        // CodeStyle is public on nuget.org; enforce credential-free restore by its inputs.
        // Name-independent, so a regression cannot slip through by renaming the credential.
        // Any BuildKit secret in the restore stage reintroduces a build-time input the public
        // Dockerfile must not need, whatever the secret is called.
        _ = dockerfile.Should().NotContain("--mount=type=secret");
        // The whole GitHub Packages host, not just this org's feed: a fork or a rename would
        // otherwise reintroduce an authenticated source that the owner-scoped assertion missed.
        _ = nuget.Should().NotContain("nuget.pkg.github.com");
        _ = nuget.Should().NotContain("packageSourceCredentials");
    }
}
