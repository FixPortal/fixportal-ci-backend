using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Dashboard.Endpoints;
using FixPortal.Ci.Backend.Api.Dashboard.Model;
using FixPortal.Ci.Backend.Api.Dashboard.Services;
using NodaTime;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Api;

/// <summary>
/// G10: <c>/api/live</c> reports a stall only after <c>max(20 x RefreshSeconds, 900 s)</c> from the
/// later of the last publish and process start. A mis-set window restart-loops a slow refresh or
/// never restarts a stalled loop, so the window is pinned directly with explicit instants rather than
/// through HTTP, where boundary ages would depend on the wall clock.
/// </summary>
public class LiveStalenessTests
{
    private static readonly Instant Now = Instant.FromUtc(2026, 12, 1, 12, 0, 0);

    // refreshSeconds, snapshot age, process age (null = absent), expected stalled.
    // 20 x r is under the 900 s floor below r = 45, equal at 45 and above it beyond.
    [Theory]
    [InlineData(20, 900, null, false)]
    [InlineData(20, 901, null, true)]
    [InlineData(10, 901, null, true)]
    [InlineData(45, 900, null, false)]
    [InlineData(45, 901, null, true)]
    [InlineData(60, 1000, null, false)]
    [InlineData(60, 1200, null, false)]
    [InlineData(60, 1201, null, true)]
    [InlineData(120, 2400, null, false)]
    [InlineData(120, 2401, null, true)]
    [InlineData(20, null, 900, false)]
    [InlineData(20, null, 901, true)]
    [InlineData(60, null, 1200, false)]
    [InlineData(60, null, 1201, true)]
    // The reference is the LATER of publish and start: a fresh start grants a restored stale snapshot
    // the full window, and a fresh publish outlives an old process start.
    [InlineData(20, 5000, 10, false)]
    [InlineData(20, 10, 5000, false)]
    [InlineData(20, 5000, 901, true)]
    [InlineData(20, 901, 5000, true)]
    public void A_stall_is_reported_only_beyond_the_larger_of_twenty_cycles_and_the_floor(
        int refreshSeconds,
        int? snapshotAgeSeconds,
        int? processAgeSeconds,
        bool expected
    )
    {
        var state = StateAged(snapshotAgeSeconds, processAgeSeconds);

        DashboardEndpoints.IsRefreshStalled(state, Now, refreshSeconds).Should().Be(expected);
    }

    [Fact]
    public void Nothing_is_stalled_before_any_reference_instant_exists()
    {
        DashboardEndpoints.IsRefreshStalled(new DashboardSnapshotState(), Now, 20).Should().BeFalse();
    }

    [Fact]
    public void A_credential_failure_is_never_reported_as_a_stall()
    {
        var state = StateAged(100_000, 100_000);
        state.SetAuthError("401");

        DashboardEndpoints.IsRefreshStalled(state, Now, 20).Should().BeFalse();
    }

    private static DashboardSnapshotState StateAged(int? snapshotAgeSeconds, int? processAgeSeconds)
    {
        var state = new DashboardSnapshotState(processAgeSeconds is { } p ? Now - Duration.FromSeconds(p) : null);
        if (snapshotAgeSeconds is { } s)
        {
            var snapshot = new DashboardSnapshot(Now - Duration.FromSeconds(s), "FixPortal", [], [], null);
            state.Update(snapshot, snapshot);
        }

        return state;
    }
}
