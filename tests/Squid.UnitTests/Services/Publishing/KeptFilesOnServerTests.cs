using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What Squid asks a server about one volume with kept files, and what it makes of the answer. The script runs in a real bash, with a <c>docker</c> that answers from a folder; the real Docker has its own test.</summary>
public class KeptFilesOnServerTests : IDisposable
{
    private const string Volume = "squid-shop-p7-e3-files-2";

    // volumes/NAME holds the labels, containers the names of those that have the volume. What it removes goes, and "fail" names the command that fails.
    private const string StubDocker = """
        #!/bin/bash
        cd "$(dirname "$0")"
        case "$1 $2" in "$(cat fail 2>/dev/null)") echo "daemon says no" >&2; exit 1 ;; esac
        case "$1 $2" in
          "volume ls") ls volumes ;;
          "volume inspect") cat "volumes/${!#}" ;;
          "volume rm") if [ -s containers ]; then exit 1; fi; rm "volumes/$3" ;;
          "ps -a") cat containers ;;
          "system df") if [ -e hangs ]; then sleep 30; fi; printf 'other 9GB\nsquid-shop-p7-e3-files-2 12.3MB\nsquid-shop-p7-e3-files-21 1GB\n' ;;
          *) echo "not expected: $*" >&2; exit 9 ;;
        esac
        """;

    private readonly string _server = Directory.CreateTempSubdirectory("kept-files-").FullName;
    private readonly Mock<ITargetScriptRunner> _scripts = new();
    private readonly ServerVolume _volume = new() { Volume = Volume, ProjectId = 7, EnvironmentId = 3 };
    private readonly Machine _machine = new() { Id = 1, Name = "web-01" };

    public KeptFilesOnServerTests()
    {
        Directory.CreateDirectory(Path.Combine(_server, "volumes"));
        Write("docker", StubDocker);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(_server, "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Write("containers", "");
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>((_, script, _, _) => RunAsync(script));
    }

    public void Dispose() => Directory.Delete(_server, recursive: true);

    private void Write(string file, string content) => File.WriteAllText(Path.Combine(_server, file), content);

    private void Has(string volume, string labels) => Write($"volumes/{volume}", labels + "\n");

    private bool IsThere(string volume) => File.Exists(Path.Combine(_server, "volumes", volume));

    private KeptFilesOnServer Server() => new(_scripts.Object, new ServiceMessageParser());

    private Task<KeptFilesAnswer> AskAsync(bool delete) => delete ? Server().DeleteAsync(_machine, _volume, CancellationToken.None) : Server().LookAsync(_machine, _volume, CancellationToken.None);

    private async Task<ScriptExecutionResult> RunAsync(string script)
    {
        Write("script.sh", script);
        var info = new ProcessStartInfo("/bin/bash", [Path.Combine(_server, "script.sh")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["PATH"] = $"{_server}:/usr/bin:/bin";

        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        return new ScriptExecutionResult { Success = process.ExitCode == 0, ExitCode = process.ExitCode, LogLines = [.. output.Split('\n')], StderrLines = [.. (await errors).Split('\n')] };
    }

    // labels of the volume (null: it is not there), containers that have it → the answers to looking and to deleting
    [Theory]
    [InlineData("7/3/files", "", "present", "deleted")]
    [InlineData("7/3/files", "shop\nshop-old\n", "present", "used")]
    [InlineData(null, "", "missing", "missing")]
    [InlineData("8/3/files", "", "foreign", "foreign")]
    [InlineData("7/4/files", "", "foreign", "foreign")]
    [InlineData("7/3/", "", "foreign", "foreign")]
    [InlineData("//", "", "foreign", "foreign")]
    public async Task OnlyAVolumeOfThisApp_ThatNothingHas_IsDeleted(string labels, string containers, string look, string delete)
    {
        if (OperatingSystem.IsWindows()) return;

        Has(Volume + "1", "7/3/files");
        Has("x-" + Volume, "7/3/files");
        if (labels != null) Has(Volume, labels);
        Write("containers", containers);

        var seen = await AskAsync(delete: false);
        (seen.State, seen.Size, string.Join('\n', seen.UsedBy)).ShouldBe((look, look == "present" ? "12.3MB" : "", look == "present" ? containers.TrimEnd() : ""));
        IsThere(Volume).ShouldBe(labels != null, "looking deletes nothing");

        var answer = await AskAsync(delete: true);
        (answer.State, string.Join('\n', answer.UsedBy)).ShouldBe((delete, delete == "used" ? containers.TrimEnd() : ""));
        IsThere(Volume).ShouldBe(labels != null && delete != "deleted");
        (IsThere(Volume + "1"), IsThere("x-" + Volume)).ShouldBe((true, true), "names that only contain the one it is about");
    }

    [Theory]
    [InlineData("volume ls")]
    [InlineData("volume inspect")]
    [InlineData("ps -a")]
    [InlineData("volume rm")]
    public async Task WhenDockerDoesNotSay_NothingIsTakenForGone(string failing)
    {
        if (OperatingSystem.IsWindows()) return;

        Has(Volume, "7/3/files");
        Write("fail", failing);

        (await Should.ThrowAsync<KeptFilesServerException>(() => AskAsync(delete: true))).Message.ShouldStartWith("web-01 did not answer");

        IsThere(Volume).ShouldBeTrue();
    }

    [Theory]
    [InlineData("fail", "system df")]
    [InlineData("hangs", "")]
    public async Task WithoutASize_TheRestIsStillTold(string file, string content)
    {
        if (OperatingSystem.IsWindows()) return;

        Has(Volume, "7/3/files");
        Write(file, content);
        _scripts.Setup(s => s.RunAsync(_machine, It.Is<string>(script => script.Contains("\nSIZE_SECONDS=15\n")), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>((_, script, _, _) => RunAsync(script.Replace("SIZE_SECONDS=15", "SIZE_SECONDS=1")).WaitAsync(TimeSpan.FromSeconds(20)));

        var seen = await AskAsync(delete: false);

        (seen.State, seen.Size).ShouldBe(("present", ""));
    }

    [Theory]
    [InlineData(true, "nothing for Squid")]
    [InlineData(true, "##squid[keptFilesAnswer state=\"YWxsIGdvb2Q=\"]")]        // "all good" is no answer it knows
    [InlineData(false, "##squid[keptFilesAnswer state=\"ZGVsZXRlZA==\"]")]      // "deleted", but the script failed
    public async Task AnythingButAClearAnswer_IsAFailure(bool success, string line)
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ReturnsAsync(new ScriptExecutionResult { Success = success, LogLines = [line] });

        await Should.ThrowAsync<KeptFilesServerException>(() => AskAsync(delete: true));
    }

    [Theory]
    [InlineData(true, " It is not known whether the files were deleted: look again.")]
    [InlineData(false, "")]
    public async Task AServerThatCannotBeReached_IsSaidByName_AndThatItMayHaveDeletedThem(bool delete, string more)
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no route"));

        (await Should.ThrowAsync<KeptFilesServerException>(() => AskAsync(delete))).Message.ShouldBe("web-01 did not answer about the kept files: no route." + more);
    }

    [Fact]
    public async Task WhoeverGivesUpWaiting_GetsNoFailureOfTheServer()
    {
        _scripts.Setup(s => s.RunAsync(_machine, It.IsAny<string>(), ScriptSyntax.Bash, It.IsAny<CancellationToken>())).Returns<Machine, string, ScriptSyntax, CancellationToken>((_, _, _, ct) => Task.FromCanceled<ScriptExecutionResult>(ct));

        await Should.ThrowAsync<OperationCanceledException>(() => Server().LookAsync(_machine, _volume, new CancellationToken(true)));
    }

    [Fact]
    public void WhatItIsAbout_ReachesTheScriptOnlyAsBase64()
    {
        var script = KeptFilesOnServer.Script(new ServerVolume { Volume = "x'; rm -rf / #{A}", ProjectId = 7, EnvironmentId = 3 }, delete: true);

        script.ShouldNotContain("rm -rf");
        script.ShouldNotContain("#{");
        script.ShouldContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("7/3")));
        script.ShouldNotContain("{{Delete}}");
    }
}
