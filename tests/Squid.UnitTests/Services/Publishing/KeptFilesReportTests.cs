using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.ServerVolumes;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Which volumes with kept files Squid believes a script to have, and which it tells the next one of.</summary>
public class KeptFilesReportTests
{
    private const string Mine = "squid-shop-p7-e3-files-";

    private static string Line(string folder, string volume, string before = "") => $"##squid[keptFiles folder=\"{B64(folder)}\" volume=\"{B64(volume)}\" before=\"{B64(before)}\"]";

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static KeptFilesReport Read(params string[] lines) => KeptFilesReport.Read(new ServiceMessageParser(), lines, 7, 3);

    [Theory]
    [InlineData("", Mine + "1")]
    [InlineData(Mine + "1", Mine + "1 " + Mine + "2")]
    public void TheVolumeInUse_ComesAfterTheOneBefore(string before, string expected)
    {
        var report = Read("other", Line("/data", expected.Split(' ')[^1], before));

        report.Folder.ShouldBe("/data");
        string.Join(' ', report.Volumes).ShouldBe(expected);
    }

    [Fact]
    public void TheLastLineCounts() => Read(Line("/data", Mine + "1"), Line("/data", Mine + "2")).Volumes.ShouldBe([Mine + "2"]);

    // An app can print such a line. Squid would look for these volumes, and later offer to delete them.
    [Theory]
    [InlineData("/data", "squid-shop-p8-e3-files-1", "")]                 // another app's
    [InlineData("/data", "squid-shop-p7-e4-files-1", "")]                 // another environment's
    [InlineData("/data", Mine + "2", "squid-shop-p8-e3-files-1")]
    [InlineData("/data", "postgres-data", "")]
    [InlineData("/data", Mine + "1\nx", "")]
    [InlineData("/data", Mine + "1 other", "")]
    [InlineData("/data", "", Mine + "1")]
    [InlineData("/etc", Mine + "1", "")]
    [InlineData("/a b", Mine + "1", "")]
    public void AnythingElse_IsNotBelieved(string folder, string volume, string before) => Read(Line(folder, volume, before)).ShouldBeNull();

    [Fact]
    public void WithoutALine_ThereIsNoReport()
    {
        Read("just a log line").ShouldBeNull();
        KeptFilesReport.Read(new ServiceMessageParser(), null, 7, 3).ShouldBeNull();
    }

    [Theory]
    [InlineData(true, "/data squid-b\n/data squid-a")]
    [InlineData(false, null)]     // an ordinary project
    public async Task EachServer_IsToldOfItsOwnFiles(bool isApp, string expected)
    {
        var volumes = new Mock<IServerVolumeStore>();
        volumes.Setup(v => v.FindFilesAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync([Row(1, 3, "squid-b"), Row(1, 3, "squid-a"), Row(1, 4, "squid-other-environment")]);
        var ctx = new DeploymentTaskContext { Project = new Project { Id = 7, Json = isApp ? new PublishedProjectMarker("shop", "dockerfile", "h").ToJson() : "{}" }, Deployment = new Deployment { EnvironmentId = 3 } };
        ctx.AllTargetsContext.AddRange([new DeploymentTargetContext { Machine = new Machine { Id = 1 } }, new DeploymentTargetContext { Machine = new Machine { Id = 2 } }]);

        await new TellKeptFilesPhase(volumes.Object).ExecuteAsync(ctx, CancellationToken.None);

        ctx.AllTargetsContext[0].EndpointVariables.SingleOrDefault(v => v.Name == "Squid.Publish.KeptFiles")?.Value.ShouldBe(expected ?? "nothing");
        ctx.AllTargetsContext[0].EndpointVariables.Count.ShouldBe(isApp ? 1 : 0);
        ctx.AllTargetsContext[1].EndpointVariables.ShouldBeEmpty("it never had any");
    }

    private static ServerVolume Row(int machineId, int environmentId, string volume) => new() { MachineId = machineId, EnvironmentId = environmentId, Folder = "/data", Volume = volume };
}
