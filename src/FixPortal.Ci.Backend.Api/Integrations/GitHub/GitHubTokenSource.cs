using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NodaTime;

namespace FixPortal.Ci.Backend.Api.Integrations.GitHub;

/// <summary>
/// Supplies the bearer token for GitHub calls. Exists so the client does not care whether
/// it is authenticating with a personal access token or as a GitHub App installation —
/// the App path needs an async, expiring, refreshable token, and a static PAT does not.
/// </summary>
public interface IGitHubTokenSource
{
    Task<string> GetTokenAsync(CancellationToken ct);
}

/// <summary>The configured personal access token, unchanged for the process lifetime.</summary>
public sealed class StaticGitHubTokenSource(IOptions<GitHubOptions> gitHub) : IGitHubTokenSource
{
    public Task<string> GetTokenAsync(CancellationToken ct) => Task.FromResult(gitHub.Value.Token);
}

/// <summary>
/// Mints installation access tokens for a GitHub App: sign a short-lived JWT with the
/// App's private key, exchange it for an installation token, cache that until shortly
/// before it expires.
/// </summary>
/// <remarks>
/// Installation tokens last an hour. They are refreshed early rather than on failure,
/// because discovering expiry by 401 would surface as an auth error on an unrelated call
/// and, worse, would trip the health state that a real credential problem is supposed to
/// signal.
/// </remarks>
public sealed class GitHubAppTokenSource(
    HttpClient httpClient,
    IOptions<GitHubAppOptions> appOptions,
    IOptions<GitHubOptions> gitHub,
    IClock clock,
    ILogger<GitHubAppTokenSource> logger
) : IGitHubTokenSource
{
    // Refresh with time to spare: a token that expires mid-sweep would fail a request
    // that had already been paid for in rate budget.
    private static readonly Duration RefreshMargin = Duration.FromMinutes(5);

    // GitHub rejects a JWT whose exp is more than 10 minutes out, and clock skew between
    // us and GitHub is real, so this is deliberately short and iat is backdated.
    private static readonly Duration JwtLifetime = Duration.FromMinutes(9);
    private static readonly Duration JwtBackdate = Duration.FromSeconds(60);

    // After a failed mint, callers fail fast for this long instead of every concurrent
    // sweep re-signing a JWT and re-POSTing against an API that just refused us.
    private static readonly Duration MintFailureBackoff = Duration.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private Instant _expiresAt = Instant.MinValue;
    private Instant _mintFailedUntil = Instant.MinValue;
    private bool _mintFailureWasAuth;
    private string? _installationId;

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { Length: > 0 } cached && clock.GetCurrentInstant() + RefreshMargin < _expiresAt)
        {
            return cached;
        }

        await _gate.WaitAsync(ct);
        try
        {
            // Re-check inside the gate: several sweeps can arrive at an expiry together,
            // and minting one token each would be wasteful and needlessly rate-limited.
            if (_token is { Length: > 0 } fresh && clock.GetCurrentInstant() + RefreshMargin < _expiresAt)
            {
                return fresh;
            }

            // Inside the refresh margin the cached token is still valid. A transport failure
            // on the early refresh must not discard it; an auth refusal still surfaces.
            var stillValid = _token is { Length: > 0 } && clock.GetCurrentInstant() < _expiresAt;

            if (clock.GetCurrentInstant() < _mintFailedUntil)
            {
                return ServeCachedOrThrow(stillValid, null);
            }

            try
            {
                return await MintAsync(ct);
            }
            // Every way a mint can fail arms the backoff: besides an auth refusal or a non-success
            // status, GitHub can answer 200 with no token or malformed JSON, and a hung mint times out.
            // A caller's own cancellation is not a mint failure and propagates.
            catch (Exception ex)
                when (ex is GitHubAuthException or HttpRequestException or InvalidOperationException or JsonException
                    || ex is TaskCanceledException && !ct.IsCancellationRequested
                )
            {
                _mintFailedUntil = clock.GetCurrentInstant() + MintFailureBackoff;
                _mintFailureWasAuth = ex is GitHubAuthException;
                // The mint may have outlasted the cached token, so validity is read again here.
                stillValid = _token is { Length: > 0 } && clock.GetCurrentInstant() < _expiresAt;
                return ServeCachedOrThrow(stillValid, ex);
            }
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    // A failed mint serves the still-valid cached token unless it was an auth failure.
    // Otherwise it throws the original failure, or on a backoff fast-fail one of the
    // same kind, so a transport blip never reads as a credential failure.
    private string ServeCachedOrThrow(bool stillValid, Exception? original)
    {
        if (!_mintFailureWasAuth && stillValid)
        {
            return _token!;
        }

        const string backoff = "GitHub App token mint failed recently; failing fast until the backoff elapses.";
        throw original ?? (_mintFailureWasAuth ? new GitHubAuthException(backoff) : new HttpRequestException(backoff));
    }

    private async Task<string> MintAsync(CancellationToken ct)
    {
        var jwt = CreateJwt();
        _installationId ??= await ResolveInstallationIdAsync(jwt, ct);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"app/installations/{_installationId}/access_tokens"
        );
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        AddAppHeaders(request);

        using var response = await httpClient.SendAsync(request, ct);

        // A 404 on a DISCOVERED installation id means uninstall/reinstall: the id is
        // stale, so forget it and let the next mint re-discover rather than 404ing
        // until the process restarts. A configured id is the operator's to fix.
        // Either way the App being uninstalled IS a credential failure, so it leaves
        // as GitHubAuthException like the 401/403 below.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (appOptions.Value.InstallationId is not { Length: > 0 })
            {
                _installationId = null;
            }
            throw new GitHubAuthException(
                "GitHub App token mint returned 404; the App is not installed where it was, or the installation id is stale."
            );
        }

        // 401/403 here is a credential failure — a revoked or uninstalled App — and must
        // surface as GitHubAuthException so it reaches /api/health via SetAuthError; a
        // raw HttpRequestException would only be logged by the refresh pipeline.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new GitHubAuthException(
                $"GitHub App token mint was refused ({(int)response.StatusCode}); the App credential is revoked, uninstalled, or mis-scoped."
            );
        }
        _ = response.EnsureSuccessStatusCode();

        var minted = await response.Content.ReadFromJsonAsync<InstallationTokenResponse>(ct);
        if (minted?.Token is not { Length: > 0 })
        {
            throw new InvalidOperationException("GitHub returned no installation token.");
        }

        _token = minted.Token;
        _expiresAt = minted.ExpiresAt is { } expiresAt
            ? Instant.FromDateTimeOffset(expiresAt)
            : clock.GetCurrentInstant() + Duration.FromMinutes(60);
        logger.LogInformation(
            "Minted a GitHub App installation token for installation {Installation}, valid until {ExpiresAt}.",
            _installationId,
            _expiresAt
        );
        return _token;
    }

    private async Task<string> ResolveInstallationIdAsync(string jwt, CancellationToken ct)
    {
        if (appOptions.Value.InstallationId is { Length: > 0 } configured)
        {
            return configured;
        }

        // Discovered rather than configured so reinstalling the App does not require a
        // redeploy — the installation id changes, the owner does not.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"orgs/{gitHub.Value.Owner}/installation");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        AddAppHeaders(request);

        using var response = await httpClient.SendAsync(request, ct);
        // Same mapping as the mint: an auth refusal here is a credential failure and
        // must leave as GitHubAuthException so /api/health can see it.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new GitHubAuthException(
                $"GitHub App installation lookup was refused ({(int)response.StatusCode}); the App credential is revoked or mis-scoped."
            );
        }
        _ = response.EnsureSuccessStatusCode();

        var installation = await response.Content.ReadFromJsonAsync<InstallationResponse>(ct);
        return installation?.Id?.ToString()
            ?? throw new InvalidOperationException(
                $"The GitHub App is not installed on {gitHub.Value.Owner}, or the App cannot see the installation."
            );
    }

    private static void AddAppHeaders(HttpRequestMessage request)
    {
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.Add("User-Agent", "fixportal-ci-backend");
        request.Headers.Add("Accept", "application/vnd.github+json");
    }

    /// <summary>
    /// RS256 JWT, hand-rolled rather than pulling in a JWT library for one 3-field token.
    /// internal so the encoding is testable without a live App.
    /// </summary>
    internal string CreateJwt()
    {
        var options = appOptions.Value;
        var now = clock.GetCurrentInstant();

        var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8.ToArray());
        var payload = Base64Url(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    // Backdated: GitHub rejects a JWT issued in its future, and a second
                    // or two of clock skew is normal.
                    iat = (now - JwtBackdate).ToUnixTimeSeconds(),
                    exp = (now + JwtLifetime).ToUnixTimeSeconds(),
                    iss = options.AppId,
                }
            )
        );

        var signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(NormalisePem(options.PrivateKeyPem!));
        // RS256 is defined as RSASSA-PKCS1-v1_5 (RFC 7518 s3.3) and GitHub accepts only RS256
        // for App JWTs, so PSS is not an option. S5542 targets encryption padding; this is a signature.
#pragma warning disable S5542
        var signature = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542

        return $"{header}.{payload}.{Base64Url(signature)}";
    }

    /// <summary>
    /// Restores real newlines to a PEM that has been flattened to literal "\n", which is
    /// what happens whenever a multi-line secret travels through an environment variable
    /// or a deployment parameter. ImportFromPem rejects the flattened form outright.
    /// </summary>
    internal static string NormalisePem(string pem) => pem.Replace("\\n", "\n").Replace("\r\n", "\n").Trim();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // expires_at binds by explicit name: the web defaults map camelCase, not snake_case,
    // so without the attribute the property silently never binds and the caller's 60-minute
    // fallback is the only lifetime the token ever gets. DateTimeOffset rather than
    // NodaTime.Instant because this call's serializer options have no NodaTime converter —
    // binding Instant here would throw JsonException on every mint. Converted to Instant
    // at the boundary by the caller.
    private sealed record InstallationTokenResponse(
        string? Token,
        [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt
    );

    private sealed record InstallationResponse(long? Id);
}
