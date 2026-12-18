using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Dashboard.Configuration;
using FixPortal.Ci.Backend.Api.Dashboard.Endpoints;
using FixPortal.Ci.Backend.Api.Dashboard.Model;
using FixPortal.Ci.Backend.Api.Dashboard.Services;
using FixPortal.Ci.Backend.Api.Integrations.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Testing;
using NodaTime.Text;
using NSubstitute;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Api;

public class DashboardEndpointTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";

    private HttpClient CreateClient(DashboardSnapshot? seed) => CreateClient(seed, adminKey: null);

    private HttpClient CreateClient(DashboardSnapshot? seed, string? adminKey) =>
        CreateClient(seed, adminKey, githubHandler: null);

    private HttpClient CreateClient(
        DashboardSnapshot? seed,
        string? adminKey,
        HttpMessageHandler? githubHandler,
        PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>? mergeStates = null,
        bool exposePrivateToGuests = false,
        bool allowAutoRedirect = true,
        string? environment = null,
        DashboardSnapshotState? sharedState = null
    ) =>
        factory
            .WithWebHostBuilder(builder =>
            {
                // Satisfy GitHub token ValidateOnStart so the test host can start.
                _ = builder.UseSetting("GitHub:Token", "test-token");
                if (adminKey is not null)
                {
                    _ = builder.UseSetting("Admin:AdminKey", adminKey);
                }
                if (environment is not null)
                {
                    _ = builder.UseSetting("environment", environment);
                }
                if (exposePrivateToGuests)
                {
                    _ = builder.UseSetting("Admin:ExposePrivateToGuests", "true");
                }
                _ = builder.ConfigureServices(services =>
                {
                    // No background polling in tests; seed the in-memory holder the
                    // endpoint reads from.
                    _ = services.RemoveAll<IHostedService>();
                    _ = services.RemoveAll<DashboardSnapshotState>();
                    var state = sharedState ?? new DashboardSnapshotState();
                    if (seed is not null)
                    {
                        state.Update(seed, DashboardSnapshotState.ComputePublicSnapshot(seed, seed.PublicCiTrend));
                    }
                    _ = services.AddSingleton(state);
                    if (mergeStates is not null)
                    {
                        _ = services.RemoveAll<PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>>();
                        _ = services.AddSingleton(mergeStates);
                    }
                    if (githubHandler is not null)
                    {
                        _ = services.RemoveAll<GitHubOrgClient>();
                        _ = services.AddSingleton(_ => new HttpClient(githubHandler)
                        {
                            BaseAddress = new Uri("https://api.github.com/"),
                        });
                        _ = services.AddSingleton(provider => new GitHubOrgClient(
                            provider.GetRequiredService<HttpClient>(),
                            Options.Create(new GitHubOptions { Owner = "FixPortal", Token = "test-token" }),
                            Options.Create(
                                new DashboardOptions { SnapshotPath = "snapshot.json", RefreshSeconds = 60 }
                            ),
                            new GitHubETagStore(),
                            state
                        ));
                    }
                });
            })
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = allowAutoRedirect });

    internal sealed class MergeHandler(HttpStatusCode statusCode, string body, Action? beforeResponse = null)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Disposed.TrySetResult();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            RequestCount++;
            Method = request.Method;
            Path = request.RequestUri?.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            beforeResponse?.Invoke();
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class ConflictReadBarrier(
        IReadOnlyDictionary<int, PrMergeState> values,
        CancellationToken cancellationToken
    ) : IReadOnlyDictionary<int, PrMergeState>
    {
        private int _armed;
        private int _reads;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public PrMergeState this[int key] => values[key];
        public IEnumerable<int> Keys => values.Keys;
        public IEnumerable<PrMergeState> Values => values.Values;
        public int Count => values.Count;

        public bool ContainsKey(int key) => values.ContainsKey(key);

        public IEnumerator<KeyValuePair<int, PrMergeState>> GetEnumerator() => values.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool TryGetValue(int key, out PrMergeState value)
        {
            if (Volatile.Read(ref _armed) != 1)
            {
                throw new InvalidOperationException(
                    "Cache callback must begin after the actual GitHub conflict response."
                );
            }
            if (Interlocked.Increment(ref _reads) == 1)
            {
                Entered.TrySetResult();
                Release.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
            }
            return values.TryGetValue(key, out value!);
        }
    }

    [Fact]
    public async Task Test_host_should_dispose_its_GitHub_client()
    {
        using var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        await using (var testFactory = new WebApplicationFactory<Program>())
        {
            var tests = new DashboardEndpointTests(testFactory);
            using var client = tests.CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
            using var request = CreateMergeRequest("public-repo", 42);
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            handler.RequestCount.Should().Be(1);
            handler.Disposed.Task.IsCompleted.Should().BeFalse();
        }

        // Program.RunAsync can finish disposing the host on its own continuation.
        await handler.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private sealed class RefreshedHeadHandler(string head) : HttpMessageHandler
    {
        public int RepositoryRequests { get; private set; }
        public int PullRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            string body;
            switch (path)
            {
                case "/orgs/FixPortal/repos":
                    RepositoryRequests++;
                    body =
                        """[{"name":"public-repo","html_url":"https://github.com/FixPortal/public-repo","private":false,"archived":false,"default_branch":"main"}]""";
                    break;
                case "/repos/FixPortal/public-repo/actions/workflows":
                    body = """{"workflows":[]}""";
                    break;
                case "/repos/FixPortal/public-repo/pulls":
                    PullRequests++;
                    body =
                        $$$"""[{"number":42,"title":"New head","user":{"login":"alice"},"html_url":"https://github.com/FixPortal/public-repo/pull/42","draft":false,"created_at":"2026-01-01T00:00:00Z","head":{"sha":"{{{head}}}"}}]""";
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected refresh fixture path: {path}");
            }
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                }
            );
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed class TimeoutThenSuccessHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public List<string?> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            Paths.Add(request.RequestUri?.AbsolutePath);
            if (RequestCount == 1)
            {
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("GitHub timed out"));
            }
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"merged":true,"sha":"next-explicit-sha"}""",
                        Encoding.UTF8,
                        "application/json"
                    ),
                }
            );
        }
    }

    private sealed class BlockingMergeHandler : HttpMessageHandler
    {
        private readonly Lock _concurrencyLock = new();
        private int _active;
        private int _requestCount;

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaxConcurrency { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var active = Interlocked.Increment(ref _active);
            lock (_concurrencyLock)
            {
                MaxConcurrency = Math.Max(MaxConcurrency, active);
            }
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                FirstEntered.TrySetResult();
            }
            else
            {
                SecondEntered.TrySetResult();
            }

            await Release.Task.WaitAsync(cancellationToken);
            _ = Interlocked.Decrement(ref _active);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"merged":true,"sha":"abc123"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static async Task WaitForQueuedMergeGateWaitersAsync(int expectedWaiters, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (DashboardEndpoints.PendingMergeGateWaiters("public-repo", 42) == expectedWaiters)
            {
                return;
            }
            await Task.Delay(10, ct);
        }
        throw new TimeoutException($"Expected {expectedWaiters} requests queued at the merge semaphore.");
    }

    [Fact]
    public async Task Get_snapshot_should_return_latest_dashboard_snapshot()
    {
        var refreshedAt = Instant.FromUtc(2026, 5, 28, 18, 0);
        var snapshot = new DashboardSnapshot(
            refreshedAt,
            "FixPortal",
            [
                new RepositorySnapshot(
                    "repo",
                    "https://github.com/FixPortal/repo",
                    false, // public: the endpoint under test strips private repos, so a
                    // private seed here would make repositories[0] never exist.
                    [
                        new WorkflowSnapshot(
                            "CI",
                            "ci.yml",
                            SignalState.Success,
                            new WorkflowRun(
                                "completed",
                                "success",
                                "https://x",
                                "t",
                                1,
                                "main",
                                "push",
                                Instant.FromUtc(2026, 5, 28, 17, 0)
                            )
                        ),
                    ],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [new SummaryCount("success", 1)],
            null
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        // §4: the original assertion here only checked status/content-type and would
        // have passed even for an empty or wrong snapshot returned as 200 JSON. Read
        // the body and pin it against the seed, as the sibling private-filter tests
        // in this file already do.
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        _ = doc.RootElement.GetProperty("org").GetString().Should().Be("FixPortal");
        _ = doc
            .RootElement.GetProperty("refreshedAt")
            .GetString()
            .Should()
            .Be(InstantPattern.ExtendedIso.Format(refreshedAt));
        var repo0 = doc.RootElement.GetProperty("repositories")[0];
        _ = repo0.GetProperty("name").GetString().Should().Be("repo");
        _ = repo0.GetProperty("workflows")[0].GetProperty("state").GetString().Should().Be("success");
    }

    [Fact]
    public async Task Unknown_routes_should_redirect_to_the_public_CI_page()
    {
        using var client = CreateClient(seed: null, adminKey: null, githubHandler: null, allowAutoRedirect: false);

        using var response = await client.GetAsync("/unknown-route", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
        _ = response.Headers.Location.Should().Be(new Uri("https://www.fixportal.org/ci"));
    }

    [Theory]
    [InlineData("/openapi/v1.json", "application/json")]
    [InlineData("/scalar/v1", "text/html")]
    public async Task Api_documentation_routes_are_available_in_development(string path, string mediaType)
    {
        using var client = CreateClient(seed: null);

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
    }

    [Theory]
    [InlineData("/openapi/v1.json", HttpStatusCode.NotFound)]
    [InlineData("/scalar/v1", HttpStatusCode.MovedPermanently)]
    public async Task Api_documentation_routes_are_not_exposed_in_production(string path, HttpStatusCode status)
    {
        using var client = CreateClient(
            seed: null,
            adminKey: null,
            githubHandler: null,
            allowAutoRedirect: false,
            environment: "Production"
        );

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(status);
        if (status == HttpStatusCode.MovedPermanently)
        {
            _ = response.Headers.Location.Should().Be(new Uri("https://www.fixportal.org/ci"));
        }
    }

    // CB-H7: the HTTP wire contract must serialize enums as camelCase strings (not
    // integers) and NodaTime Instants as parseable ISO-8601 instants — no test at
    // the HTTP layer read either before. Removing the JsonStringEnumConverter or
    // ConfigureForNodaTime in Program.cs would break every frontend consumer with
    // nothing here failing until now.
    [Fact]
    public async Task Get_snapshot_should_serialize_workflow_state_as_camelCase_enum_and_refreshedAt_as_an_instant()
    {
        var runInstant = Instant.FromUtc(2026, 5, 28, 17, 0);
        var refreshedAt = Instant.FromUtc(2026, 5, 28, 18, 0);
        var snapshot = new DashboardSnapshot(
            refreshedAt,
            "FixPortal",
            [
                new RepositorySnapshot(
                    "repo",
                    "https://github.com/FixPortal/repo",
                    false,
                    [
                        new WorkflowSnapshot(
                            "CI",
                            "ci.yml",
                            SignalState.Failure,
                            new WorkflowRun("completed", "failure", "https://x", "t", 1, "main", "push", runInstant)
                        ),
                    ],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [],
            null
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var workflow = doc.RootElement.GetProperty("repositories")[0].GetProperty("workflows")[0];
        // The enum must serialize as the camelCase string "failure", never a bare integer.
        _ = workflow.GetProperty("state").ValueKind.Should().Be(JsonValueKind.String);
        _ = workflow.GetProperty("state").GetString().Should().Be("failure");
        // The Instant must round-trip as a parseable ISO-8601 instant, not a numeric
        // tick count and not throw during deserialization.
        var refreshedAtRaw = doc.RootElement.GetProperty("refreshedAt").GetString();
        var parsed = InstantPattern.ExtendedIso.Parse(refreshedAtRaw!);
        _ = parsed.Success.Should().BeTrue();
        _ = parsed.Value.Should().Be(refreshedAt);
    }

    [Fact]
    public async Task Get_snapshot_should_serialize_ci_trend_state_as_camelCase_enum()
    {
        var bucket = new CiTrendBucket(Instant.FromUtc(2026, 5, 28, 17, 0), CiTrendState.Failing);
        var snapshot = new DashboardSnapshot(
            Instant.FromUtc(2026, 5, 28, 18, 0),
            "FixPortal",
            [],
            [],
            null,
            [bucket],
            [bucket]
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var state = doc.RootElement.GetProperty("ciTrend")[0].GetProperty("state");
        _ = state.ValueKind.Should().Be(JsonValueKind.String);
        _ = state.GetString().Should().Be("failing");
    }

    [Fact]
    public async Task Get_snapshot_should_return_no_content_before_first_refresh()
    {
        var client = CreateClient(seed: null);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Unknown_api_route_should_return_404_not_the_spa_shell()
    {
        var client = CreateClient(seed: null);

        var response = await client.GetAsync("/api/does-not-exist", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_snapshot_should_exclude_private_repositories_from_response()
    {
        var snapshot = new DashboardSnapshot(
            Instant.FromUtc(2026, 6, 1, 0, 0),
            "FixPortal",
            [
                new RepositorySnapshot(
                    "public-repo",
                    "https://github.com/FixPortal/public-repo",
                    false,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
                new RepositorySnapshot(
                    "private-repo",
                    "https://github.com/FixPortal/private-repo",
                    true,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [],
            null
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var repos = doc.RootElement.GetProperty("repositories");
        _ = repos.GetArrayLength().Should().Be(1);
        _ = repos[0].GetProperty("name").GetString().Should().Be("public-repo");
    }

    [Fact]
    public async Task Get_snapshot_can_expose_private_repositories_when_explicitly_configured()
    {
        using var client = CreateClient(
            SnapshotWithPrivateRepo(),
            adminKey: null,
            githubHandler: null,
            exposePrivateToGuests: true
        );

        using var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        var repositories = document.RootElement.GetProperty("repositories");
        _ = repositories.GetArrayLength().Should().Be(2);
        _ = repositories
            .EnumerateArray()
            .Select(repo => repo.GetProperty("name").GetString())
            .Should()
            .Contain("private-repo");
    }

    [Fact]
    public async Task Get_snapshot_should_return_empty_repositories_when_all_are_private()
    {
        var snapshot = new DashboardSnapshot(
            Instant.FromUtc(2026, 6, 1, 0, 0),
            "FixPortal",
            [
                new RepositorySnapshot(
                    "private-repo-1",
                    "https://github.com/FixPortal/private-repo-1",
                    true,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
                new RepositorySnapshot(
                    "private-repo-2",
                    "https://github.com/FixPortal/private-repo-2",
                    true,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [],
            null
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        _ = doc.RootElement.GetProperty("repositories").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Get_snapshot_should_return_all_repositories_when_all_are_public()
    {
        var snapshot = new DashboardSnapshot(
            Instant.FromUtc(2026, 6, 1, 0, 0),
            "FixPortal",
            [
                new RepositorySnapshot(
                    "public-repo-1",
                    "https://github.com/FixPortal/public-repo-1",
                    false,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
                new RepositorySnapshot(
                    "public-repo-2",
                    "https://github.com/FixPortal/public-repo-2",
                    false,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [],
            null
        );
        var client = CreateClient(snapshot);

        var response = await client.GetAsync("/api/dashboard/snapshot", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var repos = doc.RootElement.GetProperty("repositories");
        _ = repos.GetArrayLength().Should().Be(2);
        _ = repos[0].GetProperty("name").GetString().Should().Be("public-repo-1");
        _ = repos[1].GetProperty("name").GetString().Should().Be("public-repo-2");
    }

    [Fact]
    public async Task Snapshot_should_allow_cross_origin_get_from_configured_origin()
    {
        var client = factory
            .WithWebHostBuilder(b =>
            {
                _ = b.UseSetting("GitHub:Token", "test-token");
                _ = b.UseSetting("Cors:AllowedOrigins:0", "https://app.fixportal.org");
                _ = b.ConfigureServices(s =>
                {
                    _ = s.RemoveAll<IHostedService>();
                    _ = s.RemoveAll<DashboardSnapshotState>();
                    _ = s.AddSingleton(new DashboardSnapshotState());
                });
            })
            .CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot");
        request.Headers.Add("Origin", "https://app.fixportal.org");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.Headers.GetValues("Access-Control-Allow-Origin").Should().Contain("https://app.fixportal.org");
    }

    [Fact]
    public async Task Snapshot_should_not_emit_cors_header_for_unconfigured_origin()
    {
        var client = factory
            .WithWebHostBuilder(b =>
            {
                _ = b.UseSetting("GitHub:Token", "test-token");
                _ = b.UseSetting("Cors:AllowedOrigins:0", "https://app.fixportal.org");
                _ = b.ConfigureServices(s =>
                {
                    _ = s.RemoveAll<IHostedService>();
                    _ = s.RemoveAll<DashboardSnapshotState>();
                    _ = s.AddSingleton(new DashboardSnapshotState());
                });
            })
            .CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot");
        request.Headers.Add("Origin", "https://evil.example.com");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    // CB-C1: /api/dashboard/snapshot/admin is the only path that returns private
    // repos and the only shared-secret gate in the API. These four cases pin the
    // fail-closed contract: no header, a wrong key, and an unconfigured key must
    // all 401; only the correct key gets the full (private-inclusive) snapshot.
    internal const string AdminKey = "a-valid-admin-key-1234";

    internal static DashboardSnapshot SnapshotWithPrivateRepo() =>
        new(
            Instant.FromUtc(2026, 6, 1, 0, 0),
            "FixPortal",
            [
                new RepositorySnapshot(
                    "public-repo",
                    "https://github.com/FixPortal/public-repo",
                    false,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
                new RepositorySnapshot(
                    "private-repo",
                    "https://github.com/FixPortal/private-repo",
                    true,
                    [],
                    [],
                    null,
                    [],
                    []
                ),
            ],
            [],
            null
        );

    [Fact]
    public async Task Admin_snapshot_should_return_401_when_no_key_header_is_present()
    {
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey);

        var response = await client.GetAsync("/api/dashboard/snapshot/admin", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Admin_snapshot_should_prevent_shared_cache_reuse_before_authorization()
    {
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey);

        var response = await client.GetAsync("/api/dashboard/snapshot/admin", TestContext.Current.CancellationToken);

        var cacheControl = response.Headers.CacheControl;
        _ = cacheControl.Should().NotBeNull();
        _ = cacheControl.Private.Should().BeTrue();
        _ = cacheControl.NoStore.Should().BeTrue();
        _ = response.Headers.Vary.Should().BeEquivalentTo("X-Admin-Key", "Authorization");
    }

    [Fact]
    public async Task Authorized_admin_snapshot_remains_private_and_uncacheable()
    {
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot/admin");
        request.Headers.Add("X-Admin-Key", AdminKey);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = response.Headers.CacheControl!.Private.Should().BeTrue();
        _ = response.Headers.CacheControl.NoStore.Should().BeTrue();
        _ = response.Headers.Vary.Should().Contain("X-Admin-Key");
    }

    [Fact]
    public async Task Admin_snapshot_should_return_401_when_the_key_is_wrong()
    {
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot/admin");
        request.Headers.Add("X-Admin-Key", "definitely-the-wrong-key");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Admin_snapshot_should_return_401_when_no_admin_key_is_configured()
    {
        // Empty AdminKey is the fail-closed default (Admin:AdminKey unset) — the
        // endpoint must reject unconditionally, never fall through to Results.Ok.
        var client = CreateClient(SnapshotWithPrivateRepo(), adminKey: "");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot/admin");
        request.Headers.Add("X-Admin-Key", "anything-at-all");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Admin_snapshot_should_return_200_with_private_repos_when_the_key_is_correct()
    {
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard/snapshot/admin");
        request.Headers.Add("X-Admin-Key", AdminKey);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        var names = doc
            .RootElement.GetProperty("repositories")
            .EnumerateArray()
            .Select(r => r.GetProperty("name").GetString())
            .ToList();
        _ = names.Should().Contain("public-repo");
        _ = names.Should().Contain("private-repo");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("definitely-the-wrong-key")]
    public async Task Merge_should_return_401_when_the_admin_key_is_missing_or_wrong(string? adminKey)
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42, adminKey);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
        _ = handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData("{", null, HttpStatusCode.Unauthorized)]
    [InlineData("{", AdminKey, HttpStatusCode.BadRequest)]
    [InlineData("{\"repo\":\"public-repo\",\"pullNumber\":\"not-a-number\"}", AdminKey, HttpStatusCode.BadRequest)]
    public async Task Merge_should_authenticate_before_returning_a_json_error_for_an_invalid_body(
        string body,
        string? adminKey,
        HttpStatusCode expectedStatus
    )
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/merge");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (adminKey is not null)
        {
            request.Headers.Add("X-Admin-Key", adminKey);
        }

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(expectedStatus);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
        _ = handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Merge_should_reject_an_unknown_repository_without_calling_GitHub()
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("unknown-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
        _ = handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task Merge_should_return_503_when_no_snapshot_is_available()
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(seed: null, AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
        _ = handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Merge_should_reject_a_non_positive_pull_request_number(int pullNumber)
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", pullNumber);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
        _ = handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData("public-repo")]
    [InlineData("private-repo")]
    public async Task Merge_should_rebase_the_pull_request_and_return_its_sha(string repo)
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest(repo, 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var responseBody = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        _ = responseBody.RootElement.GetProperty("merged").GetBoolean().Should().BeTrue();
        _ = responseBody.RootElement.GetProperty("sha").GetString().Should().Be("abc123");
        _ = handler.Method.Should().Be(HttpMethod.Put);
        _ = handler.Path.Should().Be($"/repos/FixPortal/{repo}/pulls/42/merge");
        using var githubBody = JsonDocument.Parse(handler.Body!);
        _ = githubBody.RootElement.GetProperty("merge_method").GetString().Should().Be("rebase");
        _ = githubBody.RootElement.GetProperty("sha").GetString().Should().Be(HeadSha);
    }

    [Theory]
    [InlineData("""{"merged":false,"sha":"abc123","message":"Not merged"}""")]
    [InlineData("""{"merged":true,"sha":""}""")]
    [InlineData("""{"merged":true}""")]
    public async Task Merge_should_not_report_success_when_a_200_response_did_not_merge(string githubBody)
    {
        var handler = new MergeHandler(HttpStatusCode.OK, githubBody);
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _ = handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Merge_should_reject_a_request_without_the_selected_head_sha()
    {
        var handler = new MergeHandler(HttpStatusCode.OK, """{"merged":true,"sha":"abc123"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/merge");
        request.Content = JsonContent.Create(new { repo = "public-repo", pullNumber = 42 });
        request.Headers.Add("X-Admin-Key", AdminKey);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _ = handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Merge_should_map_a_non_mergeable_GitHub_response_to_409(HttpStatusCode githubStatus)
    {
        var handler = new MergeHandler(githubStatus, """{"message":"Pull request is not mergeable"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _ = (await ReadErrorAsync(response)).Should().Be("Pull request is not mergeable");
    }

    [Fact]
    public async Task Merge_rejection_should_replace_the_cached_verdict_for_the_selected_head()
    {
        var mergeStates = new PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>();
        mergeStates.Update(
            "public-repo",
            new Dictionary<int, PrMergeState> { [42] = new(42, true, "MERGEABLE", "CLEAN", HeadSha) }
        );
        var handler = new MergeHandler(HttpStatusCode.Conflict, """{"message":"Head branch was modified"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler, mergeStates);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _ = mergeStates.TryGet("public-repo", out var cached).Should().BeTrue();
        var rejected = cached![42];
        _ = rejected.HeadSha.Should().Be(HeadSha);
        _ = rejected.IsDraft.Should().BeTrue();
        _ = rejected.IsMergeClean.Should().BeFalse();
        var pr = new PullRequest(
            42,
            "Ready PR",
            "alice",
            "https://github.com/FixPortal/public-repo/pull/42",
            false,
            Instant.FromUtc(2026, 5, 31, 0, 0),
            HeadSha: HeadSha
        );
        _ = DashboardRefreshService
            .ApplyReadyToMerge([pr], cached, reviewsConfigured: false, new HashSet<string>())
            .Should()
            .ContainSingle()
            .Which.ReadyToMerge.Should()
            .BeFalse();
    }

    // A request-path patch must not give unexpired sibling verdicts a fresh TTL window:
    // only a full worker write refreshes the entry's age.
    [Fact]
    public async Task Merge_rejection_should_not_extend_the_age_of_sibling_verdicts()
    {
        var clock = new FakeClock(Instant.FromUtc(2026, 1, 1, 0, 0));
        var mergeStates = new PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>(clock, Duration.FromSeconds(360));
        mergeStates.Update(
            "public-repo",
            new Dictionary<int, PrMergeState> { [7] = new(7, false, "MERGEABLE", "CLEAN", HeadSha) }
        );
        clock.Advance(Duration.FromSeconds(300));
        var handler = new MergeHandler(HttpStatusCode.Conflict, """{"message":"Head branch was modified"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler, mergeStates);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        clock.Advance(Duration.FromSeconds(100));

        _ = response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _ = mergeStates
            .TryGet("public-repo", out _)
            .Should()
            .BeFalse("400 seconds after the last worker write the entry is past its 360 second window");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Merge_rejection_should_immediately_update_the_served_snapshot(bool admin)
    {
        var seed = SnapshotWithPrivateRepo();
        var ready = new PullRequest(
            42,
            "Ready PR",
            "alice",
            "https://github.com/FixPortal/public-repo/pull/42",
            false,
            seed.RefreshedAt,
            ReadyToMerge: true,
            HeadSha: HeadSha
        );
        seed = seed with
        {
            Repositories = seed
                .Repositories.Select(repo => repo.Name == "public-repo" ? repo with { PullRequests = [ready] } : repo)
                .ToArray(),
        };
        using var handler = new MergeHandler(HttpStatusCode.Conflict, """{"message":"Head branch was modified"}""");
        using var client = CreateClient(seed, AdminKey, handler);
        if (admin)
        {
            client.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        }
        var path = admin ? "/api/dashboard/snapshot/admin" : "/api/dashboard/snapshot";
        using var before = await client.GetAsync(path, TestContext.Current.CancellationToken);
        before.StatusCode.Should().Be(HttpStatusCode.OK);
        using var initial = JsonDocument.Parse(
            await before.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        initial
            .RootElement.GetProperty("repositories")[0]
            .GetProperty("pullRequests")[0]
            .GetProperty("readyToMerge")
            .GetBoolean()
            .Should()
            .BeTrue();

        using var request = CreateMergeRequest("public-repo", 42);
        using var rejection = await client.SendAsync(request, TestContext.Current.CancellationToken);
        rejection.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var after = await client.GetAsync(path, TestContext.Current.CancellationToken);
        after.StatusCode.Should().Be(HttpStatusCode.OK);
        using var current = JsonDocument.Parse(
            await after.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        var served = current.RootElement.GetProperty("repositories")[0].GetProperty("pullRequests")[0];
        served.GetProperty("number").GetInt32().Should().Be(42);
        served.GetProperty("headSha").GetString().Should().Be(HeadSha);
        served.GetProperty("readyToMerge").GetBoolean().Should().BeFalse();
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task Stale_merge_rejection_should_not_replace_a_newer_cached_head()
    {
        const string newerHead = "abcdef0123456789abcdef0123456789abcdef01";
        var newer = new PrMergeState(42, false, "MERGEABLE", "CLEAN", newerHead);
        var mergeStates = new PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>();
        mergeStates.Update("public-repo", new Dictionary<int, PrMergeState> { [42] = newer });
        var handler = new MergeHandler(HttpStatusCode.Conflict, """{"message":"Head branch was modified"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler, mergeStates);
        using var request = CreateMergeRequest("public-repo", 42);

        _ = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = mergeStates.TryGet("public-repo", out var cached).Should().BeTrue();
        _ = cached![42].Should().BeSameAs(newer);
    }

    [Fact]
    public async Task Merge_rejection_racing_a_cache_publication_should_preserve_the_newer_head_and_sibling()
    {
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        var original = new PrMergeState(42, false, "MERGEABLE", "CLEAN", HeadSha);
        var barrier = new ConflictReadBarrier(new Dictionary<int, PrMergeState> { [42] = original }, ceiling.Token);
        var mergeStates = new PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>();
        mergeStates.Update("public-repo", barrier);
        using var handler = new MergeHandler(
            HttpStatusCode.Conflict,
            """{"message":"Head branch was modified"}""",
            barrier.Arm
        );
        using var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler, mergeStates);
        using var request = CreateMergeRequest("public-repo", 42);
        Task<HttpResponseMessage>? pending = null;
        HttpResponseMessage? response = null;
        Exception? primaryFailure = null;
        try
        {
            pending = Task.Run(() => client.SendAsync(request, ceiling.Token), ceiling.Token);
            await barrier.Entered.Task.WaitAsync(ceiling.Token);
            handler.RequestCount.Should().Be(1);
            handler.Method.Should().Be(HttpMethod.Put);
            handler.Path.Should().Be("/repos/FixPortal/public-repo/pulls/42/merge");

            const string newerHead = "abcdef0123456789abcdef0123456789abcdef01";
            var newer = new PrMergeState(42, false, "MERGEABLE", "CLEAN", newerHead);
            var sibling = new PrMergeState(43, true, "UNKNOWN", "UNKNOWN", "sibling-head");
            IReadOnlyDictionary<int, PrMergeState> published = new Dictionary<int, PrMergeState>
            {
                [42] = newer,
                [43] = sibling,
            };
            mergeStates.Update("public-repo", published);
            barrier.Release.TrySetResult();
            response = await pending.WaitAsync(ceiling.Token);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            mergeStates.TryGet("public-repo", out var cached).Should().BeTrue();
            cached!
                [42]
                .HeadSha.Should()
                .Be(newerHead, "the request callback must retry against the concurrently published head");
            cached[42].Should().BeSameAs(newer);
            cached[43]
                .Should()
                .BeSameAs(sibling, "the concurrent publication's sibling must survive the request update");
            cached.Should().BeSameAs(published);
            ceiling.IsCancellationRequested.Should().BeFalse();
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            barrier.Release.TrySetResult();
            try
            {
                if (pending is not null)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    var completedResponse = await pending.WaitAsync(cleanup.Token);
                    response ??= completedResponse;
                }
            }
            catch (Exception cleanupFailure) when (primaryFailure is not null)
            {
                Console.WriteLine($"CachePublicationCleanupFailure: {cleanupFailure}");
            }
            finally
            {
                response?.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_stale_merge_rejection_should_preserve_the_head_published_by_an_overlapping_actual_refresh()
    {
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        var state = new DashboardSnapshotState();
        var mergeStates = new PerRepoCache<IReadOnlyDictionary<int, PrMergeState>>();
        var barrier = new ConflictReadBarrier(
            new Dictionary<int, PrMergeState> { [42] = new(42, false, "MERGEABLE", "CLEAN", HeadSha) },
            ceiling.Token
        );
        mergeStates.Update("public-repo", barrier);
        using var rejectionHandler = new MergeHandler(
            HttpStatusCode.Conflict,
            """{"message":"Old head rejected"}""",
            barrier.Arm
        );
        using var client = CreateClient(
            SnapshotWithPrivateRepo(),
            AdminKey,
            rejectionHandler,
            mergeStates,
            sharedState: state
        );
        client.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        const string newerHead = "abcdef0123456789abcdef0123456789abcdef01";
        using var refreshHandler = new RefreshedHeadHandler(newerHead);
        using var refreshHttp = new HttpClient(refreshHandler, disposeHandler: false);
        refreshHttp.BaseAddress = new Uri("https://api.github.com/");
        var gitHubOptions = Options.Create(new GitHubOptions { Owner = "FixPortal", Token = "fixture-token" });
        var dashboardOptions = Options.Create(
            new DashboardOptions { SnapshotPath = "unused-fixture.json", RefreshSeconds = 60 }
        );
        var github = new GitHubOrgClient(refreshHttp, gitHubOptions, dashboardOptions, new GitHubETagStore(), state);
        var clock = new FakeClock(Instant.FromUtc(2030, 1, 1, 0, 0));
        var store = Substitute.For<IDashboardSnapshotStore>();
        store.SaveAsync(Arg.Any<DashboardSnapshot>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var refresh = new DashboardRefreshService(
            github,
            new GitHubInventoryCache(github, clock, dashboardOptions),
            store,
            state,
            new PerRepoCache<RepoMetrics>(),
            new PerRepoCache<IReadOnlyList<JobSignal>>(),
            new PerRepoCache<IReadOnlyList<JobSignal>>(),
            new PerRepoCache<MergedPullRequest>(),
            new PerRepoCache<IReadOnlyDictionary<int, CachedReviewSignals>>(),
            mergeStates,
            Options.Create(new ReviewSignalsOptions { Enabled = false }),
            gitHubOptions,
            clock,
            NullLogger<DashboardRefreshService>.Instance
        );
        using var request = CreateMergeRequest("public-repo", 42);
        Task<HttpResponseMessage>? pendingRejection = null;
        Task? pendingRefresh = null;
        HttpResponseMessage? rejection = null;
        Exception? primaryFailure = null;
        try
        {
            pendingRejection = Task.Run(() => client.SendAsync(request, ceiling.Token), ceiling.Token);
            await barrier.Entered.Task.WaitAsync(ceiling.Token);
            rejectionHandler.RequestCount.Should().Be(1);
            mergeStates.Update(
                "public-repo",
                new Dictionary<int, PrMergeState> { [42] = new(42, false, "MERGEABLE", "CLEAN", newerHead) }
            );
            pendingRefresh = refresh.RefreshAsync(ceiling.Token);
            await pendingRefresh.WaitAsync(ceiling.Token);
            refreshHandler.RepositoryRequests.Should().Be(1);
            refreshHandler.PullRequests.Should().Be(1);
            await store.Received(1).SaveAsync(Arg.Any<DashboardSnapshot>(), Arg.Any<CancellationToken>());
            await AssertRefreshedHeadServedAsync(client, newerHead, ceiling.Token);

            barrier.Release.TrySetResult();
            rejection = await pendingRejection.WaitAsync(ceiling.Token);
            rejection.StatusCode.Should().Be(HttpStatusCode.Conflict);
            await AssertRefreshedHeadServedAsync(client, newerHead, ceiling.Token);
            ceiling.IsCancellationRequested.Should().BeFalse();
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            barrier.Release.TrySetResult();
            await ObserveRefreshRejectionTasksAsync(pendingRefresh, pendingRejection, rejection, primaryFailure);
        }
    }

    private static async Task ObserveRefreshRejectionTasksAsync(
        Task? pendingRefresh,
        Task<HttpResponseMessage>? pendingRejection,
        HttpResponseMessage? rejection,
        Exception? primaryFailure
    )
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cleanupFailures = new List<Exception>();
        try
        {
            try
            {
                if (pendingRefresh is not null)
                {
                    await pendingRefresh.WaitAsync(cleanup.Token);
                }
            }
            catch (Exception cleanupFailure)
            {
                cleanupFailures.Add(cleanupFailure);
            }
            try
            {
                if (pendingRejection is not null)
                {
                    var completedResponse = await pendingRejection.WaitAsync(cleanup.Token);
                    rejection ??= completedResponse;
                }
            }
            catch (Exception cleanupFailure)
            {
                cleanupFailures.Add(cleanupFailure);
            }
            if (cleanupFailures.Count > 0)
            {
                if (primaryFailure is null)
                {
                    throw new AggregateException("RefreshRejectionCleanupFailure", cleanupFailures);
                }
                foreach (var cleanupFailure in cleanupFailures)
                {
                    Console.WriteLine($"RefreshRejectionCleanupFailure: {cleanupFailure}");
                }
            }
        }
        finally
        {
            rejection?.Dispose();
        }
    }

    private static async Task AssertRefreshedHeadServedAsync(
        HttpClient client,
        string expectedHead,
        CancellationToken ct
    )
    {
        foreach (var path in new[] { "/api/dashboard/snapshot", "/api/dashboard/snapshot/admin" })
        {
            using var response = await client.GetAsync(path, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            body.RootElement.GetProperty("refreshedAt").GetString().Should().Be("2030-01-01T00:00:00Z");
            var repositories = body.RootElement.GetProperty("repositories");
            repositories.GetArrayLength().Should().Be(1);
            repositories[0].GetProperty("name").GetString().Should().Be("public-repo");
            var pulls = repositories[0].GetProperty("pullRequests");
            pulls.GetArrayLength().Should().Be(1);
            pulls[0].GetProperty("number").GetInt32().Should().Be(42);
            pulls[0].GetProperty("headSha").GetString().Should().Be(expectedHead);
            pulls[0]
                .GetProperty("readyToMerge")
                .GetBoolean()
                .Should()
                .BeTrue("the actual refresh's newer head must survive the stale merge rejection");
        }
    }

    [Fact]
    public async Task Concurrent_merge_requests_for_the_same_pull_request_should_be_serialized()
    {
        var handler = new BlockingMergeHandler();
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        using var firstRequest = CreateMergeRequest("public-repo", 42);
        using var secondRequest = CreateMergeRequest("public-repo", 42);

        HttpResponseMessage? firstResponse = null;
        HttpResponseMessage? secondResponse = null;
        try
        {
            var first = client.SendAsync(firstRequest, ceiling.Token);
            await handler.FirstEntered.Task.WaitAsync(ceiling.Token);
            var second = client.SendAsync(secondRequest, ceiling.Token);
            await WaitForQueuedMergeGateWaitersAsync(1, ceiling.Token);
            _ = handler
                .SecondEntered.Task.IsCompleted.Should()
                .BeFalse("the second request is queued and must wait behind the first");
            handler.Release.TrySetResult();
            firstResponse = await first.WaitAsync(ceiling.Token);
            secondResponse = await second.WaitAsync(ceiling.Token);
        }
        finally
        {
            handler.Release.TrySetResult();
            firstResponse?.Dispose();
            secondResponse?.Dispose();
        }

        _ = handler.MaxConcurrency.Should().Be(1);
        _ = firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Merge_should_still_map_a_405_without_a_json_body_to_409()
    {
        var handler = new MergeHandler(HttpStatusCode.MethodNotAllowed, "");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _ = (await ReadErrorAsync(response)).Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Merge_should_map_other_GitHub_failures_to_502()
    {
        var handler = new MergeHandler(HttpStatusCode.InternalServerError, """{"message":"GitHub is unavailable"}""");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _ = (await ReadErrorAsync(response)).Should().Be("GitHub is unavailable");
    }

    [Fact]
    public async Task Merge_should_map_a_GitHub_timeout_to_502()
    {
        var client = CreateClient(
            SnapshotWithPrivateRepo(),
            AdminKey,
            new ThrowingHandler(new TaskCanceledException("GitHub timed out"))
        );
        using var request = CreateMergeRequest("public-repo", 42);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _ = (await ReadErrorAsync(response)).Should().Be("GitHub merge request failed.");
    }

    [Fact]
    public async Task Merge_timeout_should_allow_the_next_explicit_request_for_the_same_pull_request()
    {
        using var ceiling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ceiling.CancelAfter(TimeSpan.FromSeconds(30));
        var repoName = $"timeout-next-{Guid.NewGuid():N}";
        var seed = SnapshotWithPrivateRepo();
        seed = seed with
        {
            Repositories = seed
                .Repositories.Select(repo => repo.Name == "public-repo" ? repo with { Name = repoName } : repo)
                .ToArray(),
        };
        using var handler = new TimeoutThenSuccessHandler();
        using var client = CreateClient(seed, AdminKey, handler);
        using var firstRequest = CreateMergeRequest(repoName, 42);
        using var firstResponse = await client.SendAsync(firstRequest, ceiling.Token);

        firstResponse.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        using var error = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync(ceiling.Token));
        error.RootElement.GetProperty("error").GetString().Should().Be("GitHub merge request failed.");
        handler.RequestCount.Should().Be(1);
        ceiling.IsCancellationRequested.Should().BeFalse("the first cancellation is upstream, not the request caller");

        using var nextRequest = CreateMergeRequest(repoName, 42);
        HttpResponseMessage? nextResponse = null;
        try
        {
            var nextError = await Record.ExceptionAsync(async () =>
            {
                nextResponse = await client.SendAsync(nextRequest, ceiling.Token);
            });
            nextError
                .Should()
                .BeNull("the next explicit same-key request must remain usable after an upstream timeout");
            nextResponse!
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, "the next explicit same-key request must succeed after the timeout");
            using var body = JsonDocument.Parse(await nextResponse.Content.ReadAsStringAsync(ceiling.Token));
            body.RootElement.GetProperty("merged").GetBoolean().Should().BeTrue();
            body.RootElement.GetProperty("sha").GetString().Should().Be("next-explicit-sha");
            handler.RequestCount.Should().Be(2);
            handler
                .Paths.Should()
                .Equal($"/repos/FixPortal/{repoName}/pulls/42/merge", $"/repos/FixPortal/{repoName}/pulls/42/merge");
            ceiling.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            nextResponse?.Dispose();
        }
    }

    [Fact]
    public async Task Merge_auth_failure_should_not_degrade_snapshot_health()
    {
        var handler = new MergeHandler(HttpStatusCode.Forbidden, "{}");
        var client = CreateClient(SnapshotWithPrivateRepo(), AdminKey, handler);
        using var request = CreateMergeRequest("private-repo", 42);

        var mergeResponse = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var healthResponse = await client.GetAsync("/api/health", TestContext.Current.CancellationToken);

        _ = mergeResponse.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        _ = healthResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Merge_should_block_cross_origin_post_from_the_configured_snapshot_origin()
    {
        var client = factory
            .WithWebHostBuilder(builder =>
            {
                _ = builder.UseSetting("GitHub:Token", "test-token");
                _ = builder.UseSetting("Cors:AllowedOrigins:0", "https://app.fixportal.org");
                _ = builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
            })
            .CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/dashboard/merge");
        request.Headers.Add("Origin", "https://app.fixportal.org");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type,x-admin-key");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _ = string.Join(',', response.Headers.GetValues("Access-Control-Allow-Methods")).Should().NotContain("POST");
    }

    internal static HttpRequestMessage CreateMergeRequest(string repo, int pullNumber, string? adminKey = AdminKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/dashboard/merge")
        {
            Content = JsonContent.Create(
                new
                {
                    repo,
                    pullNumber,
                    headSha = HeadSha,
                }
            ),
        };
        if (adminKey is not null)
        {
            request.Headers.Add("X-Admin-Key", adminKey);
        }
        return request;
    }

    private static async Task<string?> ReadErrorAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        return body.RootElement.GetProperty("error").GetString();
    }

    // Liveness is its own endpoint: /api/health returns 503 on an auth failure, which as a
    // liveness probe would restart-loop the container on a revoked token no restart can fix.
    // 900 seconds is the floor of the staleness window (RefreshSeconds is 20 here).
    [Theory]
    [InlineData(10, 10, false, HttpStatusCode.OK)]
    [InlineData(1000, 10, false, HttpStatusCode.OK)]
    [InlineData(1000, 1000, false, HttpStatusCode.ServiceUnavailable)]
    [InlineData(1000, 1000, true, HttpStatusCode.OK)]
    public async Task Live_should_fail_only_when_refresh_progress_is_stale_and_no_auth_error_explains_it(
        int snapshotAgeSeconds,
        int processAgeSeconds,
        bool authError,
        HttpStatusCode expected
    )
    {
        const string sentinel = "SENTINEL-PRIVATE-REPO-MUST-NOT-LEAK";
        var now = SystemClock.Instance.GetCurrentInstant();
        var state = new DashboardSnapshotState(now - Duration.FromSeconds(processAgeSeconds));
        var seed = SnapshotWithPrivateRepo() with { RefreshedAt = now - Duration.FromSeconds(snapshotAgeSeconds) };
        state.Update(seed, DashboardSnapshotState.ComputePublicSnapshot(seed));
        if (authError)
        {
            state.SetAuthError($"401 for repos/FixPortal/{sentinel}/actions/workflows");
        }
        using var client = CreateClient(null, AdminKey, githubHandler: null, sharedState: state);

        using var response = await client.GetAsync("/api/live", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(expected);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        _ = body.Should().NotContain(sentinel).And.NotContain("private-repo");
        // F7: the body states the verdict, so a probe or a person reading it is not misled.
        using var doc = JsonDocument.Parse(body);
        _ = doc
            .RootElement.GetProperty("status")
            .GetString()
            .Should()
            .Be(expected == HttpStatusCode.OK ? "Alive" : "Stalled");
    }

    // B4/G17: with no origin configured the CORS policy allows none, so a browser on any other
    // origin gets no Access-Control-Allow-Origin header from the public snapshot.
    [Fact]
    public async Task Cors_should_allow_no_origin_when_none_is_configured()
    {
        var client = factory
            .WithWebHostBuilder(builder =>
            {
                _ = builder.UseSetting("GitHub:Token", "test-token");
                _ = builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
            })
            .CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", "https://evil.example.test");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    // CB-C2: /api/health is unauthenticated, so it must never echo state.LastAuthError
    // verbatim — that raw text embeds the failing GitHub request URL, which includes
    // the private repo name. Seed a sentinel private-repo name into LastAuthError and
    // assert it never reaches the response body.
    [Fact]
    public async Task Health_should_return_503_degraded_without_leaking_the_raw_auth_error()
    {
        const string sentinelPrivateRepoName = "SENTINEL-PRIVATE-REPO-MUST-NOT-LEAK";
        var client = factory
            .WithWebHostBuilder(builder =>
            {
                _ = builder.UseSetting("GitHub:Token", "test-token");
                _ = builder.ConfigureServices(services =>
                {
                    _ = services.RemoveAll<IHostedService>();
                    _ = services.RemoveAll<DashboardSnapshotState>();
                    var state = new DashboardSnapshotState();
                    state.SetAuthError(
                        $"GitHub authentication failed (HTTP 401 Unauthorized) for repos/FixPortal/{sentinelPrivateRepoName}/actions/workflows. Verify the configured PAT token."
                    );
                    _ = services.AddSingleton(state);
                });
            })
            .CreateClient();

        var response = await client.GetAsync("/api/health", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        _ = body.Should().NotContain(sentinelPrivateRepoName);
        using var doc = JsonDocument.Parse(body);
        _ = doc.RootElement.GetProperty("status").GetString().Should().Be("Degraded");
    }

    [Fact]
    public async Task Health_should_return_200_healthy_when_no_auth_error_is_set()
    {
        var client = factory
            .WithWebHostBuilder(builder =>
            {
                _ = builder.UseSetting("GitHub:Token", "test-token");
                _ = builder.ConfigureServices(services =>
                {
                    _ = services.RemoveAll<IHostedService>();
                    _ = services.RemoveAll<DashboardSnapshotState>();
                    _ = services.AddSingleton(new DashboardSnapshotState());
                });
            })
            .CreateClient();

        var response = await client.GetAsync("/api/health", TestContext.Current.CancellationToken);

        _ = response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(body);
        _ = doc.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
    }
}
