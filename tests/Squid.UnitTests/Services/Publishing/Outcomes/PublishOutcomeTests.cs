using System.Linq;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Outcomes;

public class PublishOutcomeTests
{
    private static readonly ServiceMessageParser Parser = new();

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string Result(string port, string host) => $"##squid[publishResult port=\"{B64(port)}\" host=\"{B64(host)}\"]";

    private static string Failure(string code, string detail) => $"##squid[publishFailure code=\"{B64(code)}\" detail=\"{B64(detail)}\"]";

    [Theory]
    [InlineData("8080", "10.0.0.5", 8080, "10.0.0.5")]
    [InlineData("8080", "", 8080, null)]
    [InlineData("8080", "evil.example.com/x", 8080, null)]
    public void AResult_GivesThePort_AndTheHostOnlyWhenItIsAnAddress(string port, string host, int expectedPort, string expectedHost)
    {
        var outcome = PublishOutcomeMessages.Read(Parser, ["building", Result(port, host), "done"]);

        outcome.ShouldSatisfyAllConditions(o => o.Port.ShouldBe(expectedPort), o => o.Host.ShouldBe(expectedHost), o => o.FailureCode.ShouldBeNull());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("80/x")]
    public void AResultWithNoValidPort_IsNoOutcome(string port) => PublishOutcomeMessages.Read(Parser, [Result(port, "10.0.0.5")]).ShouldBeNull();

    [Theory]
    [InlineData("port_mismatch", "3000", "port_mismatch", "3000")]
    [InlineData("build_failed", "", "build_failed", null)]
    [InlineData("made_up", "<script>", "unknown", null)]
    [InlineData("server_too_small", "memory", "server_too_small", "memory")]
    [InlineData("server_too_small", "disk", "server_too_small", "disk")]
    [InlineData("server_too_small", "Memory of /home/me", "server_too_small", null)]
    [InlineData("server_too_small", "512", "server_too_small", null)]
    [InlineData("build_too_long", "20", "build_too_long", "20")]
    [InlineData("agent_too_old", "PreDeploy.sh", "agent_too_old", null)]
    [InlineData("build_too_long", "20 minutes", "build_too_long", null)]
    [InlineData("build_too_long", "memory", "build_too_long", null)]
    [InlineData("build_failed", "22", "build_failed", "22")]
    [InlineData("build_failed", "memory", "build_failed", null)]
    [InlineData("made_up", "memory", "unknown", null)]
    public void AFailure_IsAKnownCode_AndADetailThatIsANumber_OrOneOfItsWords(string code, string detail, string expectedCode, string expectedDetail)
    {
        var outcome = PublishOutcomeMessages.Read(Parser, [Failure(code, detail)]);

        outcome.ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(expectedCode), o => o.FailureDetail.ShouldBe(expectedDetail), o => o.Port.ShouldBeNull());
    }

    [Theory]
    [InlineData("port_mismatch", "1", true)]
    [InlineData("port_mismatch", "true", false)]
    [InlineData("port_mismatch", "", false)]
    [InlineData("port_mismatch", null, false)]
    [InlineData("no_answer", "1", false)]
    public void ThatAPortIsTheOnlyOne_IsSaidOnlyInItsOwnWord_AndOfAWrongPort(string code, string only, bool expected)
    {
        var line = Failure(code, "3000").Replace("]", only == null ? "]" : $" only=\"{B64(only)}\"]");

        PublishOutcomeMessages.Read(Parser, [line]).IsOnlyPort.ShouldBe(expected);
        PublishOutcomeJson.Read(PublishOutcomeJson.With(null, PublishOutcomeMessages.Read(Parser, [line]))).Single().IsOnlyPort.ShouldBe(expected, "as it is kept with the task");
    }

    [Theory]
    [InlineData("keep_folder_unusable", "not_writable", "not_writable")]
    [InlineData("keep_folder_unusable", "holds_program", "holds_program")]
    [InlineData("keep_folder_unusable", "volume_inside", "volume_inside")]
    [InlineData("keep_folder_unusable", "/app/data", null)]
    [InlineData("keep_folder_unusable", "1", null)]
    [InlineData("kept_files_too_large", "1024", "1024")]
    [InlineData("kept_files_too_large", "holds_program", null)]
    [InlineData("kept_files_unclear", "shop-files-1", null)]
    [InlineData("server_too_small", "not_writable", null)]
    public void WhatIsSaidOfKeptFiles_IsOneOfTheKnownWordsOrANumber(string code, string detail, string expected)
    {
        PublishOutcomeMessages.Read(Parser, [Failure(code, detail)]).ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(code), o => o.FailureDetail.ShouldBe(expected));
    }

    [Fact]
    public void TheLastReportCounts_SoOneTheAppPrintedWhileBuildingDoesNot()
    {
        PublishOutcomeMessages.Read(Parser, [Result("9999", "6.6.6.6"), Failure("exited_at_start", "1")]).FailureCode.ShouldBe("exited_at_start");
    }

    [Fact]
    public void OtherOutput_IsNoOutcome()
    {
        PublishOutcomeMessages.Read(Parser, ["hello", "##squid[setVariable name='a' value='b']"]).ShouldBeNull();
        PublishOutcomeMessages.Read(Parser, null).ShouldBeNull();
    }

    [Fact]
    public void TheJson_KeepsOneOutcomePerTarget_AndWhateverElseIsThere()
    {
        var json = PublishOutcomeJson.With("{\"other\":1}", new PublishOutcome { MachineId = 1, FailureCode = "no_answer" });

        json = PublishOutcomeJson.With(json, new PublishOutcome { MachineId = 2, Port = 81 });
        json = PublishOutcomeJson.With(json, new PublishOutcome { MachineId = 1, Port = 80 });

        json.ShouldContain("\"other\":1");
        PublishOutcomeJson.Read(json).OrderBy(o => o.MachineId).Select(o => (o.MachineId, o.Port, o.FailureCode)).ShouldBe([(1, 80, null), (2, 81, null)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"squidPublishOutcomes\":\"text\"}")]
    public void AnyOtherJson_HasNoOutcomes(string json) => PublishOutcomeJson.Read(json).ShouldBeEmpty();

    [Fact]
    public void TheStoredKeyAndTheCodes_ArePinned()
    {
        PublishOutcomeJson.JsonKey.ShouldBe("squidPublishOutcomes", "tasks already stored with it are read by it");
        PublishFailureCodes.All.Order(StringComparer.Ordinal).ShouldBe(["agent_too_old", "build_failed", "build_too_long", "database_elsewhere", "database_files_gone", "database_not_ready", "database_password_wrong", "docker_unreachable", "error_status", "exited_at_start", "keep_folder_unusable", "kept_files_elsewhere", "kept_files_gone", "kept_files_too_large", "kept_files_unclear", "localhost_only", "no_answer", "no_docker", "out_of_memory", "port_mismatch", "port_taken", "restart_loop", "server_too_small", "unknown"]);
        (KeepFolderProblems.NotWritable, KeepFolderProblems.HoldsProgram, KeepFolderProblems.VolumeInside).ShouldBe(("not_writable", "holds_program", "volume_inside"));
        (PublishShortages.Memory, PublishShortages.Disk).ShouldBe(("memory", "disk"));
    }
}
