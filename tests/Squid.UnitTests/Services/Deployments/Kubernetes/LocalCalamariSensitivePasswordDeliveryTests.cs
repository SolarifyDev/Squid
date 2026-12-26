using System.IO;
using Env = System.Environment;
using Squid.Core.Services.Common;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.UnitTests.Support;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Settings.Scripts;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// A server-local Calamari step must not put the sensitive-variable password on the command line: argv is readable by every other script running on the server
/// (/proc/&lt;pid&gt;/cmdline). It is delivered through SQUID_CALAMARI_SENSITIVE_PASSWORD instead. Agents keep the argv form (an old Calamari there may not read the environment).
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public class LocalCalamariSensitivePasswordDeliveryTests
{
    private const string Password = "Pw-NotInArgv-12345";

    public static IEnumerable<object[]> Templates() => new[]
    {
        new object[] { "DeployByCalamari.sh", ScriptSyntax.Bash },
        new object[] { "DeployPackageByCalamari.sh", ScriptSyntax.Bash },
        new object[] { "DeployByCalamari.ps1", ScriptSyntax.PowerShell },
        new object[] { "DeployPackageByCalamari.ps1", ScriptSyntax.PowerShell }
    };

    [Fact]
    public void SensitivePasswordEnvVar_ConstantNamePinned()
    {
        CalamariPayload.SensitivePasswordEnvVar.ShouldBe("SQUID_CALAMARI_SENSITIVE_PASSWORD");
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void FillTemplate_AgentPath_KeepsPasswordOnArgv_ByteIdenticalToBefore(string template, ScriptSyntax _)
    {
        var rendered = Payload(template).FillTemplate("/w/p", "/w/v.json", "/w/s.json");

        rendered.ShouldContain($"--password={Password}");
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void FillTemplate_ServerLocal_HasNoPasswordAnywhereInTheScript(string template, ScriptSyntax _)
    {
        var rendered = Payload(template).FillTemplate("/w/p", "/w/v.json", "/w/s.json", passwordViaEnvironment: true);

        rendered.ShouldNotContain(Password);
        rendered.ShouldContain("--password=", customMessage: "the flag stays (with an empty value) so the rendered script keeps its shape; Calamari reads the environment first");
        rendered.ShouldContain("/w/s.json");
    }

    [Fact]
    public void PasswordEnvironment_NoPassword_IsNull_SoNoEmptyVariableIsSet()
    {
        Payload("DeployByCalamari.sh", password: string.Empty).PasswordEnvironment().ShouldBeNull();
    }

    [Theory]
    [InlineData("DeployByCalamari.sh", ScriptSyntax.Bash, "calamari-deploy.sh")]
    [InlineData("DeployByCalamari.ps1", ScriptSyntax.PowerShell, "calamari-deploy.ps1")]
    public async Task LocalStrategy_Calamari_PasswordGoesToTheEnvironmentNotTheScript(string template, ScriptSyntax syntax, string scriptName)
    {
        string scriptText = null;
        string arguments = null;
        Dictionary<string, string> environment = null;
        ScriptOutputSink shownTo = null;
        var request = PackagedRequest(syntax);
        request.OutputSink = (_, _) => Task.CompletedTask;
        var runner = new Mock<ILocalProcessRunner>();

        runner
            .Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<SensitiveValueMasker>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<ScriptOutputSink>()))
            .Callback<string, string, string, CancellationToken, TimeSpan?, SensitiveValueMasker, Dictionary<string, string>, ScriptOutputSink>((_, args, workDir, _, _, _, env, sink) =>
            {
                arguments = args;
                scriptText = File.ReadAllText(Path.Combine(workDir, scriptName));
                environment = env;
                shownTo = sink;
            })
            .ReturnsAsync(new ScriptExecutionResult { Success = true });

        var builder = new Mock<ICalamariPayloadBuilder>();
        builder.Setup(b => b.Build(It.IsAny<ScriptExecutionRequest>(), It.IsAny<ScriptSyntax>())).Returns(Payload(template));

        await new LocalProcessExecutionStrategy(builder.Object, runner.Object).ExecuteScriptAsync(request, CancellationToken.None);

        shownTo.ShouldBeSameAs(request.OutputSink);

        scriptText.ShouldNotContain(Password);
        arguments.ShouldNotContain(Password);
        environment.ShouldNotBeNull();
        environment.ShouldContainKeyAndValue("SQUID_CALAMARI_SENSITIVE_PASSWORD", Password);
    }

    // Real runner, real rendered bash template, fake squid-calamari that records what a concurrent script on the server could see: its command line.
    [Theory]
    [InlineData("DeployByCalamari.sh")]
    [InlineData("DeployPackageByCalamari.sh")]
    public async Task LocalStrategy_Calamari_RealProcess_ArgvHasNoPassword_EnvironmentHasIt(string template)
    {
        if (OperatingSystem.IsWindows()) return;

        var bin = Path.Combine(Path.GetTempPath(), "squid-pw-delivery-" + Guid.NewGuid().ToString("N"));
        var originalPath = Env.GetEnvironmentVariable("PATH");

        Directory.CreateDirectory(bin);

        try
        {
            var record = Path.Combine(bin, "record.txt");
            WriteFake(bin, "squid-calamari", $"printf 'ARGV:%s\\n' \"$*\" > '{record}'; printf 'ENV:%s\\n' \"$SQUID_CALAMARI_SENSITIVE_PASSWORD\" >> '{record}'; (cat /proc/$$/cmdline 2>/dev/null | tr '\\0' ' ' | sed 's/^/CMDLINE:/') >> '{record}'");
            WriteFake(bin, "kubectl", "exit 0");

            Env.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + originalPath);

            var builder = new Mock<ICalamariPayloadBuilder>();
            builder.Setup(b => b.Build(It.IsAny<ScriptExecutionRequest>(), It.IsAny<ScriptSyntax>())).Returns(Payload(template));

            var result = await new LocalProcessExecutionStrategy(builder.Object, new LocalProcessRunner(new ScriptEnvironmentSetting { RunAsRunnerUser = false })).ExecuteScriptAsync(PackagedRequest(ScriptSyntax.Bash), CancellationToken.None);

            result.Success.ShouldBeTrue(string.Join("\n", result.LogLines ?? new List<string>()));

            var seen = File.ReadAllText(record);

            seen.ShouldContain($"ENV:{Password}");
            seen.Replace($"ENV:{Password}", string.Empty).ShouldNotContain(Password, customMessage: "the password must not appear in the Calamari argv or its /proc cmdline");
        }
        finally
        {
            Env.SetEnvironmentVariable("PATH", originalPath);
            Directory.Delete(bin, recursive: true);
        }
    }

    private static void WriteFake(string dir, string name, string body)
    {
        var path = Path.Combine(dir, name);

        File.WriteAllText(path, "#!/usr/bin/env bash\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static CalamariPayload Payload(string template, string password = Password) => new()
    {
        PackageFileName = "squid.1.0.0.nupkg",
        PackageBytes = [1],
        VariableBytes = [2],
        SensitiveBytes = [3],
        SensitivePassword = password,
        TemplateBody = UtilService.GetEmbeddedScriptContent(template)
    };

    private static ScriptExecutionRequest PackagedRequest(ScriptSyntax syntax) => new()
    {
        Machine = new Machine { Name = "local" },
        ExecutionMode = ExecutionMode.PackagedPayload,
        Syntax = syntax,
        ReleaseVersion = "1.0.0",
        Variables = new List<Message.Models.Deployments.Variable.VariableDto>()
    };
}
