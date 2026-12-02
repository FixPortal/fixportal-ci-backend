using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Integrations.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Testing;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Integrations;

// The App is how the dashboard reads check runs at all: a fine-grained PAT is refused on
// statusCheckRollup and there is no "Checks" permission to grant it. It also moves the
// dashboard onto its own GraphQL points budget, so a sweep can no longer starve a human
// running gh. Both make the JWT worth pinning - a malformed one fails as an opaque 401.
public sealed class GitHubAppTokenSourceTests : IDisposable
{
    private static readonly Instant Now = Instant.FromUtc(2026, 8, 2, 20, 0, 0);
    private readonly List<HttpClient> _httpClients = [];

    public void Dispose() => _httpClients.ForEach(client => client.Dispose());

    private static string NewPrivateKeyPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    private GitHubAppTokenSource Create(string pem, out RSA verifier)
    {
        var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        verifier = rsa;

        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/") };
        _httpClients.Add(http);
        return new GitHubAppTokenSource(
            http,
            Options.Create(new GitHubAppOptions { AppId = "123456", PrivateKeyPem = pem }),
            Options.Create(new GitHubOptions { Owner = "FixPortal", Token = "unused" }),
            new FakeClock(Now),
            NullLogger<GitHubAppTokenSource>.Instance
        );
    }

    private static string DecodeSegment(string segment)
    {
        var padded = segment.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    [Fact]
    public void The_jwt_is_signed_with_the_app_key_and_verifies_against_its_public_half()
    {
        var pem = NewPrivateKeyPem();
        var source = Create(pem, out var verifier);

        var jwt = source.CreateJwt();

        var parts = jwt.Split('.');
        _ = parts.Should().HaveCount(3);
        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Convert.FromBase64String(
            parts[2].Replace('-', '+').Replace('_', '/') + new string('=', (4 - parts[2].Length % 4) % 4)
        );

        _ = verifier
            .VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .Should()
            .BeTrue();
        verifier.Dispose();
    }

    [Fact]
    public void The_jwt_is_backdated_and_expires_inside_githubs_ten_minute_ceiling()
    {
        var source = Create(NewPrivateKeyPem(), out var verifier);
        verifier.Dispose();

        var payload = JsonDocument.Parse(DecodeSegment(source.CreateJwt().Split('.')[1])).RootElement;

        var iat = payload.GetProperty("iat").GetInt64();
        var exp = payload.GetProperty("exp").GetInt64();
        var issuedAt = Instant.FromUnixTimeSeconds(iat);
        var expiresAt = Instant.FromUnixTimeSeconds(exp);

        // Backdated: GitHub rejects a JWT issued in its own future, and a second or two of
        // clock skew between us and GitHub is routine.
        _ = issuedAt.Should().BeLessThan(Now);
        // GitHub rejects anything more than 10 minutes out; the margin is deliberate.
        _ = (expiresAt - Now).Should().BeLessThan(Duration.FromMinutes(10));
        _ = (expiresAt - Now).Should().BeGreaterThan(Duration.FromMinutes(5));
        _ = payload.GetProperty("iss").GetString().Should().Be("123456");
    }

    [Theory]
    // A PEM that travelled through an environment variable or a deployment parameter
    // arrives with its newlines flattened to literal backslash-n. ImportFromPem rejects
    // that outright, and the failure reads as a bad key rather than bad plumbing.
    [InlineData("\\n")]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void A_pem_survives_whatever_the_deployment_pipeline_did_to_its_newlines(string separator)
    {
        var original = NewPrivateKeyPem().Replace("\r\n", "\n").Trim();
        var mangled = original.Replace("\n", separator);

        var restored = GitHubAppTokenSource.NormalisePem(mangled);

        // The RSA key is created AND disposed inside the delegate, which NotThrow() invokes.
        // Previously the key was a `using` local in the method body and the lambda closed
        // over it, which is what AccessToDisposedClosure warns about: the delegate outlives
        // the using scope on paper, even though the assertion happens to run it first.
        // Owning the key inside the delegate removes the capture rather than suppressing it.
        var import = () =>
        {
            using var key = RSA.Create();
            key.ImportFromPem(restored);
        };
        _ = import.Should().NotThrow();
    }

    [Fact]
    public void An_unconfigured_app_is_not_treated_as_configured()
    {
        // Guards the DI switch: a half-set App must fall back to the PAT rather than
        // start up and fail every request with an unsigned JWT.
        _ = new GitHubAppOptions().IsConfigured.Should().BeFalse();
        _ = new GitHubAppOptions { AppId = "123" }
            .IsConfigured.Should()
            .BeFalse();
        _ = new GitHubAppOptions { PrivateKeyPem = "key" }
            .IsConfigured.Should()
            .BeFalse();
        _ = new GitHubAppOptions { AppId = "123", PrivateKeyPem = "key" }
            .IsConfigured.Should()
            .BeTrue();
    }

    [Fact]
    public void The_options_never_render_the_private_key()
    {
        var options = new GitHubAppOptions { AppId = "123456", PrivateKeyPem = "-----BEGIN PRIVATE KEY-----secret" };

        _ = options.ToString().Should().NotContain("secret");
        _ = options.ToString().Should().Contain("123456");
    }

    private sealed record CapturedAppRequest(
        string Method,
        string? AbsoluteUri,
        string? AuthorizationScheme,
        string? Bearer,
        string Accept,
        string UserAgent,
        string ApiVersion,
        bool HasContent
    );

    // Scripted HTTP covers token response binding, including expires_at, and auth refusals.
    private sealed class MintHandler(
        string mintBody,
        HttpStatusCode mintStatus = HttpStatusCode.OK,
        string expiresAt = "2026-08-02T20:30:00Z"
    ) : HttpMessageHandler
    {
        public int InstallationLookups;
        public int Mints;
        public List<CapturedAppRequest> Requests { get; } = [];

        // Settable mid-test so a reinstall scenario can flip the mint response on the
        // SAME handler — the source's installation-id cache is the thing under test.
        public HttpStatusCode? MintStatusOverride;

        // Mint failures that are neither an auth refusal nor a non-success status.
        public string? MintBodyOverride;
        public Exception? MintThrows;
        public Action? OnMint;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(
                new CapturedAppRequest(
                    request.Method.Method,
                    request.RequestUri?.AbsoluteUri,
                    request.Headers.Authorization?.Scheme,
                    request.Headers.Authorization?.Parameter,
                    string.Join(",", request.Headers.Accept.Select(value => value.ToString())),
                    string.Join(" ", request.Headers.UserAgent.Select(value => value.ToString())),
                    request.Headers.TryGetValues("X-GitHub-Api-Version", out var versions)
                        ? string.Join(",", versions)
                        : "",
                    request.Content is not null
                )
            );
            var (status, body) =
                request.Method == HttpMethod.Get
                    ? (HttpStatusCode.OK, """{"id":4242}""")
                    : (
                        MintStatusOverride ?? mintStatus,
                        (MintBodyOverride ?? mintBody).Replace("__EXPIRES_AT__", expiresAt)
                    );
            if (request.Method == HttpMethod.Get)
            {
                InstallationLookups++;
            }
            else
            {
                Mints++;
                OnMint?.Invoke();
                if (MintThrows is not null)
                {
                    throw MintThrows;
                }
            }
            return Task.FromResult(
                new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
            );
        }
    }

    private sealed class ConcurrentMintHandler : HttpMessageHandler
    {
        private int _mints;

        public int Mints => Volatile.Read(ref _mints);
        public TaskCompletionSource MintEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":4242}""", Encoding.UTF8, "application/json"),
                };
            }

            _ = Interlocked.Increment(ref _mints);
            MintEntered.TrySetResult();
            await ReleaseMint.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"token":"ghs_shared","expires_at":"2026-08-02T20:30:00Z"}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
        }
    }

    private GitHubAppTokenSource CreateMinting(
        HttpMessageHandler handler,
        FakeClock clock,
        string? pem = null,
        string? installationId = null
    )
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        _httpClients.Add(http);
        return new GitHubAppTokenSource(
            http,
            Options.Create(
                new GitHubAppOptions
                {
                    AppId = "123456",
                    PrivateKeyPem = pem ?? NewPrivateKeyPem(),
                    InstallationId = installationId,
                }
            ),
            Options.Create(new GitHubOptions { Owner = "FixPortal", Token = "unused" }),
            clock,
            NullLogger<GitHubAppTokenSource>.Instance
        );
    }

    [Fact]
    public async Task A_configured_installation_should_mint_at_its_literal_id_without_discovery() =>
        await AssertMintExchangeAsync("987654", "https://api.github.com/app/installations/987654/access_tokens");

    [Fact]
    public async Task A_discovered_installation_should_mint_at_the_returned_literal_id() =>
        await AssertMintExchangeAsync(null, "https://api.github.com/app/installations/4242/access_tokens");

    private async Task AssertMintExchangeAsync(string? installationId, string expectedMintUri)
    {
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        using var signingKey = RSA.Create(2048);
        using var verifier = RSA.Create();
        verifier.ImportSubjectPublicKeyInfo(signingKey.ExportSubjectPublicKeyInfo(), out _);
        using var handler = new MintHandler("""{"token":"minted-fixture-token","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, new FakeClock(Now), signingKey.ExportPkcs8PrivateKeyPem(), installationId);

        var token = await source.GetTokenAsync(ceiling.Token);

        token.Should().Be("minted-fixture-token");
        handler.Mints.Should().Be(1);
        handler.InstallationLookups.Should().Be(installationId is null ? 1 : 0);
        handler.Requests.Should().HaveCount(installationId is null ? 2 : 1);
        var mint = handler.Requests[^1];
        mint.Method.Should().Be("POST");
        mint.AbsoluteUri.Should().Be(expectedMintUri);
        if (installationId is null)
        {
            handler.Requests[0].Method.Should().Be("GET");
            handler.Requests[0].AbsoluteUri.Should().Be("https://api.github.com/orgs/FixPortal/installation");
        }
        foreach (var request in handler.Requests)
        {
            request.HasContent.Should().BeFalse("installation lookup and token exchange are bodyless requests");
            request.Accept.Should().Be("application/vnd.github+json");
            request.UserAgent.Should().Be("fixportal-ci-backend");
            request.ApiVersion.Should().Be("2022-11-28");
            request.AuthorizationScheme.Should().Be("Bearer");
            request.Bearer.Should().NotBeNullOrWhiteSpace();
            var parts = request.Bearer!.Split('.');
            parts.Should().HaveCount(3);
            using var header = JsonDocument.Parse(DecodeSegment(parts[0]));
            header.RootElement.GetProperty("alg").GetString().Should().Be("RS256");
            header.RootElement.GetProperty("typ").GetString().Should().Be("JWT");
            using var payload = JsonDocument.Parse(DecodeSegment(parts[1]));
            payload.RootElement.GetProperty("iss").GetString().Should().Be("123456");
            payload
                .RootElement.GetProperty("iat")
                .GetInt64()
                .Should()
                .Be((Now - Duration.FromSeconds(60)).ToUnixTimeSeconds());
            payload
                .RootElement.GetProperty("exp")
                .GetInt64()
                .Should()
                .Be((Now + Duration.FromMinutes(9)).ToUnixTimeSeconds());
            var signature = Convert.FromBase64String(
                parts[2].Replace('-', '+').Replace('_', '/') + new string('=', (4 - parts[2].Length % 4) % 4)
            );
            verifier
                .VerifyData(
                    Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
                    signature,
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pkcs1
                )
                .Should()
                .BeTrue("the actual outgoing bearer must be signed by the test-generated app key");
        }
        ceiling.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task The_minted_tokens_expires_at_binds_and_drives_the_refresh()
    {
        // expires_at is 20:30 while the silent fallback would have been 21:00 (Now +
        // 60min). At 20:26 the refresh margin (5min) has entered the real expiry but
        // not the fallback one, so a second mint proves the field genuinely bound.
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);

        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromMinutes(26));
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = handler
            .Mints.Should()
            .Be(2, "20:26 + 5min margin is past the real 20:30 expiry but inside the 60min fallback");
    }

    [Fact]
    public async Task A_refused_mint_surfaces_as_an_auth_exception_for_the_health_signal()
    {
        var clock = new FakeClock(Now);
        var handler = new MintHandler("{}", HttpStatusCode.Unauthorized);
        var source = CreateMinting(handler, clock);

        var act = () => source.GetTokenAsync(TestContext.Current.CancellationToken);

        // Only GitHubAuthException drives state.SetAuthError; a raw HttpRequestException
        // here left /api/health reporting Healthy on a dead credential.
        _ = await act.Should().ThrowAsync<GitHubAuthException>();
    }

    [Fact]
    public async Task A_failed_mint_is_negatively_cached_so_callers_do_not_thunder()
    {
        var clock = new FakeClock(Now);
        var handler = new MintHandler("{}", HttpStatusCode.Unauthorized);
        var source = CreateMinting(handler, clock);

        var act = () => source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = await act.Should().ThrowAsync<GitHubAuthException>();
        _ = await act.Should().ThrowAsync<GitHubAuthException>();

        _ = handler.Mints.Should().Be(1, "the second caller must fail fast inside the backoff, not re-POST");
    }

    // The fast-fail inside the backoff must be the same KIND as the failure that armed it: a
    // transport blip must never be reported to /api/health as a credential failure.
    [Fact]
    public async Task A_transport_failure_fast_fails_as_a_transport_failure_not_a_credential_failure()
    {
        var clock = new FakeClock(Now);
        var handler = new MintHandler("{}", HttpStatusCode.ServiceUnavailable);
        var source = CreateMinting(handler, clock);

        var first = await Capture(source);
        var insideBackoff = await Capture(source);

        _ = first.Should().BeOfType<HttpRequestException>();
        _ = insideBackoff.Should().BeOfType<HttpRequestException>("503 then fast-fail is still a transport failure");
        _ = handler.Mints.Should().Be(1);

        static async Task<Exception?> Capture(GitHubAppTokenSource source)
        {
            try
            {
                _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or GitHubAuthException)
            {
                return ex;
            }
        }
    }

    [Fact]
    public async Task A_transient_mint_failure_inside_the_refresh_margin_keeps_serving_the_still_valid_token()
    {
        // Real expiry is 20:30; at 20:26 the token is inside the 5 minute refresh margin
        // but still valid, so a transport blip on the early refresh must not turn into a
        // credential failure for the next minute.
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromMinutes(26));
        handler.MintStatusOverride = HttpStatusCode.ServiceUnavailable;

        var first = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        var insideBackoff = await source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = first.Should().Be("ghs_test");
        _ = insideBackoff.Should().Be("ghs_test");
        _ = handler.Mints.Should().Be(2, "the backoff still suppresses a re-POST");

        // Once the token has really expired nothing usable remains: the transport failure
        // surfaces as itself, not as a credential failure.
        clock.Advance(Duration.FromMinutes(5));
        var expired = () => source.GetTokenAsync(TestContext.Current.CancellationToken);
        _ = await expired.Should().ThrowAsync<HttpRequestException>();
    }

    // Any mint failure, not only an auth or HTTP-status one, must arm the backoff and keep
    // serving the still-valid token. If an empty token, a malformed body or a mint timeout
    // escaped the catch, every worker would re-sign a JWT and re-POST each cycle and the token
    // inside the refresh margin would be dropped.
    [Theory]
    [InlineData("empty-token")]
    [InlineData("malformed-json")]
    [InlineData("timeout")]
    public async Task Any_mint_failure_inside_the_refresh_margin_arms_the_backoff_and_serves_the_valid_token(
        string failure
    )
    {
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromMinutes(26));
        switch (failure)
        {
            case "empty-token":
                handler.MintBodyOverride = "{}";
                break;
            case "malformed-json":
                handler.MintBodyOverride = "not json";
                break;
            default:
                handler.MintThrows = new TaskCanceledException("mint timed out");
                break;
        }

        var first = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        var insideBackoff = await source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = first.Should().Be("ghs_test");
        _ = insideBackoff.Should().Be("ghs_test");
        _ = handler.Mints.Should().Be(2, "the failed mint arms the backoff, so the second call must not re-POST");
    }

    [Fact]
    public async Task A_mint_that_fails_after_the_cached_token_expired_does_not_serve_the_expired_token()
    {
        // Real expiry is 20:30. The refresh starts at 20:29 with the token still valid, the mint
        // takes two minutes and then fails, so validity must be judged at failure time.
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromMinutes(29));
        handler.MintBodyOverride = "{}";
        handler.OnMint = () => clock.Advance(Duration.FromMinutes(2));

        var act = () => source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_caller_cancellation_during_the_mint_propagates_and_arms_no_backoff()
    {
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromMinutes(26));
        using var cancelled = new CancellationTokenSource();
        handler.OnMint = () => cancelled.Cancel();
        handler.MintThrows = new TaskCanceledException("caller cancelled", null, cancelled.Token);

        var act = () => source.GetTokenAsync(cancelled.Token);
        _ = await act.Should().ThrowAsync<OperationCanceledException>();
        handler.OnMint = null;

        handler.MintThrows = null;
        var next = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        _ = next.Should().Be("ghs_test");
        _ = handler.Mints.Should().Be(3, "a cancelled caller is not a mint failure, so the next call mints again");
    }

    [Fact]
    public async Task Concurrent_successful_callers_share_one_installation_token_mint()
    {
        var handler = new ConcurrentMintHandler();
        var source = CreateMinting(handler, new FakeClock(Now));
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        var callers = Enumerable.Range(0, 8).Select(_ => source.GetTokenAsync(ceiling.Token)).ToArray();
        IReadOnlyList<string> tokens;
        try
        {
            await handler.MintEntered.Task.WaitAsync(ceiling.Token);
            handler.ReleaseMint.TrySetResult();
            tokens = await Task.WhenAll(callers).WaitAsync(ceiling.Token);
        }
        finally
        {
            handler.ReleaseMint.TrySetResult();
        }

        _ = tokens.Should().OnlyContain(token => token == "ghs_shared");
        _ = handler.Mints.Should().Be(1);
    }

    [Fact]
    public async Task A_404_on_a_discovered_installation_id_is_forgetting_not_sticky()
    {
        // Uninstall/reinstall changes the installation id. The cached id must be dropped
        // on 404 so the next attempt (after the mint-failure backoff) re-discovers it,
        // rather than 404ing until the process restarts.
        var clock = new FakeClock(Now);
        var handler = new MintHandler("""{"token":"ghs_test","expires_at":"__EXPIRES_AT__"}""");
        var source = CreateMinting(handler, clock);

        // First mint: installation id 4242 is discovered and works.
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);
        _ = handler.InstallationLookups.Should().Be(1);

        // Expire the token, then 404 the next mint (the App was reinstalled).
        clock.Advance(Duration.FromMinutes(26));
        handler.MintStatusOverride = HttpStatusCode.NotFound;
        var act = () => source.GetTokenAsync(TestContext.Current.CancellationToken);
        _ = await act.Should().ThrowAsync<GitHubAuthException>();

        // Past the backoff, the next mint re-discovers the installation instead of
        // reusing the stale id.
        handler.MintStatusOverride = null;
        clock.Advance(Duration.FromMinutes(2));
        _ = await source.GetTokenAsync(TestContext.Current.CancellationToken);

        _ = handler.InstallationLookups.Should().Be(2, "a 404 on a discovered id must drop it so it is re-discovered");
    }
}
