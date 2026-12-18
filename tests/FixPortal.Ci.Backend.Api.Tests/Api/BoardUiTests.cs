using System.Net;
using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Tests.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Api;

/// <summary>
/// The board files are copied into the image from the published board, so they are absent from
/// this repository. These tests point the web root at a small stand-in.
/// </summary>
public sealed class BoardUiTests : IDisposable
{
    private static readonly string BoardRoot = Path.Join(AppContext.BaseDirectory, "Fixtures", "board-ui");

    private readonly List<BoardHost> _hosts = [];

    public void Dispose() => _hosts.ForEach(host => host.Dispose());

    [Theory]
    [InlineData("GET", "/")]
    [InlineData("GET", "/index.html")]
    [InlineData("GET", "/board")]
    [InlineData("HEAD", "/board")]
    [InlineData("GET", "/board?embed=fixportal-ide")]
    [InlineData("GET", "/auth")]
    [InlineData("GET", "/auth?code=0.AbC&state=x")]
    public async Task Pages_return_the_board_revalidated_and_hidden_from_search(string method, string path)
    {
        using var response = await SendAsync(method, path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        Header(response, "Cache-Control").Should().Be("no-cache");
        AssertPolicyHeaders(response);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Contains("Board fixture", StringComparison.Ordinal).Should().Be(method == "GET");
    }

    [Fact]
    public async Task Fingerprinted_assets_are_cached_for_good()
    {
        using var response = await SendAsync("GET", "/assets/app-abc123.js");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        Header(response, "Cache-Control").Should().Be("public, max-age=31536000, immutable");
        AssertPolicyHeaders(response);
    }

    [Theory]
    [InlineData("GET", "/assets/missing.js", HttpStatusCode.NotFound)]
    [InlineData("GET", "/api", HttpStatusCode.NotFound)]
    [InlineData("GET", "/api/unknown", HttpStatusCode.NotFound)]
    [InlineData("GET", "/API/unknown", HttpStatusCode.NotFound)]
    [InlineData("POST", "/api/unknown", HttpStatusCode.NotFound)]
    [InlineData("GET", "/api/index.html", HttpStatusCode.NotFound)]
    [InlineData("POST", "/board", HttpStatusCode.MethodNotAllowed)]
    public async Task Missing_files_API_paths_and_writes_never_return_the_board(
        string method,
        string path,
        HttpStatusCode expected
    )
    {
        using var response = await SendAsync(method, path);

        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    // A local run without the published board: the API works and the pages say "not found".
    [Theory]
    [InlineData("assets")]
    [InlineData("no-such-directory")]
    public async Task Without_an_index_page_the_board_is_not_found(string directory)
    {
        using var response = await SendAsync("GET", "/board", Path.Join(BoardRoot, directory));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static void AssertPolicyHeaders(HttpResponseMessage response)
    {
        Header(response, "X-Robots-Tag").Should().Be("noindex, nofollow");
        Header(response, "Content-Security-Policy")
            .Should()
            .Be(
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; "
                    + "connect-src 'self' https://login.microsoftonline.com; font-src 'self'; object-src 'none'; "
                    + "base-uri 'none'; frame-ancestors 'none'"
            );
        Header(response, "X-Content-Type-Options").Should().Be("nosniff");
        Header(response, "Referrer-Policy").Should().Be("strict-origin-when-cross-origin");
        Header(response, "Permissions-Policy")
            .Should()
            .Be("camera=(), microphone=(), geolocation=(), payment=(), usb=()");
    }

    // Read unparsed: HttpClient's typed headers reorder Cache-Control directives.
    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.NonValidated[name].ToString();

    private async Task<HttpResponseMessage> SendAsync(string method, string path, string? webRoot = null)
    {
        var host = new BoardHost(webRoot ?? BoardRoot);
        _hosts.Add(host);
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        return await host.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);
    }

    private sealed class BoardHost(string webRoot) : CiWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            _ = builder.UseWebRoot(webRoot);
            _ = builder.UseSetting("GitHub:Token", "test-token");
            _ = builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        }
    }
}
