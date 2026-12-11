using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>Fixture-only: the timestamp normaliser the canonical-route tests use to compare a write's answer with a later read.</summary>
[Trait("Category", "E2E")]
public class ServerTimestampsTests
{
    [Theory]
    [InlineData("2026-12-02T00:47:17.2625604+00:00", "2026-12-02T00:47:17.26256+00:00")]
    [InlineData("2026-12-02T00:47:17.26256+00:00", "2026-12-02T00:47:17.26256+00:00")]
    [InlineData("2026-12-02T00:47:17.0000004+00:00", "2026-12-02T00:47:17+00:00")]
    [InlineData("2026-12-02T00:47:17+00:00", "2026-12-02T00:47:17+00:00")]
    [InlineData("2026-12-02T00:47:17.1Z", "2026-12-02T00:47:17.1Z")]
    public void AtStoredPrecision_CutsFractionsToMicroseconds(string written, string stored)
    {
        ServerTimestamps.AtStoredPrecision(new JsonObject { ["at"] = written }).ShouldBe(new JsonObject { ["at"] = stored }.ToJsonString());
    }

    [Fact]
    public void AtStoredPrecision_LeavesOtherValuesAlone()
    {
        var node = new JsonObject { ["name"] = "v1.2.3456789", ["count"] = 12.3456789 };

        ServerTimestamps.AtStoredPrecision(node).ShouldBe(node.ToJsonString());
    }
}
