using System.Text.Json;
using AwesomeAssertions;
using FixPortal.Ci.Backend.Api.Dashboard.Model;
using NodaTime;
using Xunit;

namespace FixPortal.Ci.Backend.Api.Tests.Dashboard;

public class WorkflowRunContractTests
{
    // F2: HeadRepository is selection-time only. It names the fork a run came from, so it must
    // never reach the snapshot, the persisted file or any client.
    [Fact]
    public void The_head_repository_used_to_select_a_run_is_not_serialized()
    {
        var run = new WorkflowRun(
            "completed",
            "success",
            "https://github.com/FixPortal/repo/actions/runs/1",
            "CI",
            7,
            "main",
            "push",
            Instant.FromUtc(2026, 1, 1, 0, 0),
            HeadSha: "abc123",
            HeadRepository: "someone-else/fork"
        );

        var json = JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        _ = json.Should().Contain("\"headSha\":\"abc123\"", "the neighbouring field proves the serializer ran");
        _ = json.Should().NotContain("headRepository").And.NotContain("someone-else/fork");
    }
}
