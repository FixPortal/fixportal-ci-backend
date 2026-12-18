using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FixPortal.Ci.Backend.Api.Dashboard.Configuration;
using FixPortal.Ci.Backend.Api.Dashboard.Services;
using FixPortal.Ci.Backend.Api.Integrations.GitHub;
using FixPortal.Ci.Backend.Api.Security;
using Microsoft.Extensions.Options;
using NodaTime;

namespace FixPortal.Ci.Backend.Api.Dashboard.Endpoints;

public sealed record MergePullRequestRequest(string Repo, int PullNumber, string HeadSha);

public static class DashboardEndpoints
{
    private sealed class MergeGate
    {
        private int _pendingWaiters;

        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int PendingWaiters => Volatile.Read(ref _pendingWaiters);
        public int Users { get; set; }

        public async Task WaitAsync(CancellationToken ct)
        {
            var wait = Semaphore.WaitAsync(ct);
            if (wait.IsCompleted)
            {
                await wait;
                return;
            }

            _ = Interlocked.Increment(ref _pendingWaiters);
            try
            {
                await wait;
            }
            finally
            {
                _ = Interlocked.Decrement(ref _pendingWaiters);
            }
        }
    }

    private static readonly Lock MergeGatesLock = new();
    private static readonly Dictionary<(string Repo, int PullNumber), MergeGate> MergeGates = [];

    internal static int PendingMergeGateWaiters(string repo, int pullNumber)
    {
        lock (MergeGatesLock)
        {
            return MergeGates.TryGetValue((repo, pullNumber), out var gate) ? gate.PendingWaiters : 0;
        }
    }

    // Fluent endpoint-map return values are part of the conventional extension API even when this host does not chain it.
    // ReSharper disable once UnusedMethodReturnValue.Global
    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Served from the in-memory holder: no per-request disk I/O and no race
        // with the background writer. 204 until the first snapshot is available.
        // Private repositories are stripped before responding — the endpoint is
        // unauthenticated, so the server must enforce visibility, not the client.
        _ = endpoints.MapGet("/api/dashboard/snapshot", (DashboardSnapshotState state, IOptions<AdminOptions> admin) =>
        {
            var snapshot = admin.Value.ExposePrivateToGuests ? state.Current : state.Public;
            if (snapshot is null)
            {
                return Results.NoContent();
            }

            return Results.Ok(snapshot);
        });

        // What a browser needs to start a Microsoft sign-in. These are public identifiers, not
        // secrets. 204 means sign-in is off and the board stays anonymous.
        _ = endpoints.MapGet("/api/dashboard/auth", (IOptions<EntraOptions> options) =>
        {
            var entra = options.Value;
            return entra.IsConfigured
                ? Results.Ok(
                    new
                    {
                        entra.TenantId,
                        entra.ClientId,
                        Scope = $"api://{entra.ClientId}/{EntraOptions.AccessScope}",
                    }
                )
                : Results.NoContent();
        });

        // Full snapshot including private repositories. Open to a signed-in user with the
        // CiAdmin role, or to a host application that holds the shared key server-side and
        // forwards it as X-Admin-Key, so the key never reaches the browser. Returns 401 when
        // neither is presented, or neither is configured (fail-closed).
        _ = endpoints.MapGet(
            "/api/dashboard/snapshot/admin",
            (HttpRequest request, HttpResponse response, DashboardSnapshotState state, IOptions<AdminOptions> admin) =>
            {
                PreventSensitiveCaching(response);
                if (!IsAdmin(request, admin.Value.AdminKey))
                {
                    return Results.Unauthorized();
                }

                var snapshot = state.Current;
                if (snapshot is null)
                {
                    return Results.NoContent();
                }

                return Results.Ok(snapshot);
            }
        );

        _ = endpoints.MapPost("/api/dashboard/merge", HandleMergeAsync);

        // Health-check endpoint surfacing GitHub credential status (M8). Unauthenticated,
        // so it must NOT echo the raw auth-error string: that string embeds the failing
        // request URL including the private repo name (repos/{owner}/{repo}/...), which
        // would leak private repo names to anonymous callers. Return a generic message;
        // the detailed error is already logged server-side (DashboardRefreshService).
        _ = endpoints.MapGet("/api/health", (DashboardSnapshotState state) =>
        {
            if (state.LastAuthError is not null)
            {
                return Results.Json(
                    new { Status = "Degraded", Error = "GitHub credential check failing" },
                    statusCode: 503
                );
            }

            return Results.Ok(new { Status = "Healthy" });
        });

        // Container liveness probe. Unauthenticated and body-free of detail: it answers only
        // whether the refresh loop is still making progress, so a stall inside a live process
        // restarts the container. Deliberately not /api/health, which returns 503 on an auth
        // failure and would restart-loop on a revoked token.
        _ = endpoints.MapGet(
            "/api/live",
            (DashboardSnapshotState state, IClock clock, IOptions<DashboardOptions> options) =>
                IsRefreshStalled(state, clock.GetCurrentInstant(), options.Value.RefreshSeconds)
                    ? Results.Json(new { Status = "Stalled" }, statusCode: 503)
                    : Results.Ok(new { Status = "Alive" })
        );

        return endpoints;
    }

    // Stalled means no snapshot published for 20 refresh cycles (floor 15 minutes), measured
    // from the later of the last publish and process start so a restored-from-disk snapshot
    // or a cold start gets the full window; the floor outlasts a long rate-limit pause. A
    // credential failure is excluded because a restart cannot fix it.
    internal static bool IsRefreshStalled(DashboardSnapshotState state, Instant now, int refreshSeconds)
    {
        if (state.LastAuthError is not null)
        {
            return false;
        }
        var last = state.Current?.RefreshedAt;
        var started = state.StartedAt;
        Instant? reference = last is { } l && started is { } s ? Instant.Max(l, s) : last ?? started;
        return reference is { } r && now - r > Duration.FromSeconds(Math.Max(20L * refreshSeconds, 900));
    }

    private static bool IsAdmin(HttpRequest request, string? configuredKey)
    {
        return SharedKeyComparer.Matches(request.Headers["X-Admin-Key"].FirstOrDefault(), configuredKey)
            || IsSignedInAdmin(request.HttpContext.User);
    }

    // The role alone is not enough: an ID token for the same application carries it too, and only
    // an access token issued for this API has the scope. scp is a space-separated list.
    private static bool IsSignedInAdmin(ClaimsPrincipal user)
    {
        return user.IsInRole(EntraOptions.AdminRole)
            && user.FindFirst("scp")?.Value.Split(' ').Contains(EntraOptions.AccessScope) == true;
    }

    private static async Task<IResult> HandleMergeAsync(
        HttpRequest request,
        HttpResponse response,
        DashboardSnapshotState state,
        GitHubOrgClient gitHub,
        PerRepoCache<IReadOnlyDictionary<int, PrMergeState>> mergeStates,
        IOptions<AdminOptions> admin,
        CancellationToken ct
    )
    {
        PreventSensitiveCaching(response);
        if (!IsAdmin(request, admin.Value.AdminKey))
        {
            return Error(HttpStatusCode.Unauthorized, "Unauthorized.");
        }

        var (requestMerge, requestError) = await ReadAndValidateMergeRequestAsync(request, ct);
        if (requestError is not null)
        {
            return requestError;
        }
        var merge = requestMerge!;

        if (state.Current is null)
        {
            return Error(HttpStatusCode.ServiceUnavailable, "No dashboard snapshot available yet.");
        }

        var repository = state.Current.Repositories.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, merge.Repo, StringComparison.OrdinalIgnoreCase)
        );
        if (repository is null)
        {
            return Error(HttpStatusCode.NotFound, "Repository not found.");
        }

        var mergeKey = (repository.Name, merge.PullNumber);
        var gate = RentMergeGate(mergeKey);
        var entered = false;
        GitHubMergeResult result;
        try
        {
            await gate.WaitAsync(ct);
            entered = true;
            result = await gitHub.MergePullRequestAsync(repository.Name, merge.PullNumber, merge.HeadSha, ct);
        }
        catch (Exception ex)
            when (ex is GitHubAuthException or GitHubRateLimitException or HttpRequestException or JsonException
                || ex is OperationCanceledException && !ct.IsCancellationRequested
            )
        {
            return Error(HttpStatusCode.BadGateway, "GitHub merge request failed.");
        }
        finally
        {
            if (entered)
            {
                _ = gate.Semaphore.Release();
            }
            ReturnMergeGate(mergeKey, gate);
        }

        if (result.StatusCode == HttpStatusCode.OK && result.Merged && !string.IsNullOrWhiteSpace(result.Sha))
        {
            return Results.Ok(new { merged = true, sha = result.Sha });
        }

        var error = string.IsNullOrWhiteSpace(result.Message) ? "GitHub merge request failed." : result.Message;
        if (result.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict)
        {
            return RecordMergeConflict(repository.Name, merge, error, state, mergeStates);
        }
        return Error(HttpStatusCode.BadGateway, error);
    }

    private static async Task<(MergePullRequestRequest? Request, IResult? Error)> ReadAndValidateMergeRequestAsync(
        HttpRequest request,
        CancellationToken ct
    )
    {
        MergePullRequestRequest? merge;
        try
        {
            merge = await request.ReadFromJsonAsync<MergePullRequestRequest>(ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, Error(HttpStatusCode.BadRequest, "Invalid request body."));
        }
        if (merge is null)
        {
            return (null, Error(HttpStatusCode.BadRequest, "Invalid request body."));
        }
        if (merge.PullNumber <= 0)
        {
            return (null, Error(HttpStatusCode.BadRequest, "Pull number must be greater than zero."));
        }
        if (string.IsNullOrWhiteSpace(merge.HeadSha))
        {
            return (null, Error(HttpStatusCode.BadRequest, "Head SHA is required."));
        }
        return (merge, null);
    }

    private static IResult RecordMergeConflict(
        string repository,
        MergePullRequestRequest merge,
        string error,
        DashboardSnapshotState state,
        PerRepoCache<IReadOnlyDictionary<int, PrMergeState>> mergeStates
    )
    {
        // GitHub itself just said no — a real conflict or a blocked required check,
        // not a transport hiccup. Replace the cached verdict so refreshes keep it,
        // then patch the served snapshot so the pill reflects it immediately.
        mergeStates.Update(
            repository,
            current =>
            {
                PrMergeState? existing = null;
                _ = current?.TryGetValue(merge.PullNumber, out existing);
                if (
                    existing is not null
                    && !string.IsNullOrEmpty(existing.HeadSha)
                    && !DashboardRefreshService.SameHead(existing.HeadSha, merge.HeadSha)
                )
                {
                    return current!;
                }
                var updated = current?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? [];
                updated[merge.PullNumber] = new PrMergeState(
                    merge.PullNumber,
                    existing?.IsDraft ?? false,
                    "CONFLICTING",
                    "DIRTY",
                    merge.HeadSha
                );
                return updated;
            },
            keepAge: true
        );
        state.MarkNotMergeable(repository, merge.PullNumber, merge.HeadSha);
        return Error(HttpStatusCode.Conflict, error);
    }

    private static void PreventSensitiveCaching(HttpResponse response)
    {
        response.Headers.CacheControl = "private, no-store";
        response.Headers.Vary = "X-Admin-Key, Authorization";
    }

    private static MergeGate RentMergeGate((string Repo, int PullNumber) key)
    {
        lock (MergeGatesLock)
        {
            if (!MergeGates.TryGetValue(key, out var gate))
            {
                gate = new MergeGate();
                MergeGates.Add(key, gate);
            }
            gate.Users++;
            return gate;
        }
    }

    private static void ReturnMergeGate((string Repo, int PullNumber) key, MergeGate gate)
    {
        lock (MergeGatesLock)
        {
            gate.Users--;
            if (gate.Users == 0)
            {
                _ = MergeGates.Remove(key);
                gate.Semaphore.Dispose();
            }
        }
    }

    private static IResult Error(HttpStatusCode status, string message) =>
        Results.Json(new { error = message }, statusCode: (int)status);
}
