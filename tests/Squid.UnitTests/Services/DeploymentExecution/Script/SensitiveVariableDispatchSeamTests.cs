using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Common;
using Squid.Core.Settings.Halibut;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Variable;
using Squid.Calamari.Hardening;
using CalamariDecryptor = Squid.Calamari.Variables.SensitiveVariableDecryptor;

namespace Squid.UnitTests.Services.DeploymentExecution.Script;

/// <summary>
/// S-08 seam tests: a decision guard tested alone proves nothing, so these drive the REAL strategies (real payload builder, real
/// capabilities cache, real resolver) and read the bytes that actually leave on the wire / land in the work directory. Deleting the
/// resolver call in either strategy turns them red.
/// </summary>
[Collection("HalibutPollingWorkAdmissionStaticState")]
public sealed class SensitiveVariableDispatchSeamTests
{
    private const string Secret = "S-08-seam-secret";

    private readonly Mock<IHalibutClientFactory> _factory = new();
    private readonly InMemoryMachineRuntimeCapabilitiesCache _cache = new();
    private readonly List<StartScriptCommand> _started = new();

    [Theory]
    [InlineData("1.9.12", "V2__")]
    [InlineData("1.7.0", "V2__")]
    [InlineData("1.6.9", "IV__")]
    [InlineData(null, "IV__")]
    public async Task CalamariPath_EnvelopeFollowsTheMachinesCachedAgentVersion(string agentVersion, string expectedPrefix)
    {
        var bytes = await DispatchAndReadSensitiveFileAsync(agentVersion, calamari: true);

        Encoding.ASCII.GetString(bytes.Cipher, 0, 4).ShouldBe(expectedPrefix);
        new CalamariDecryptor(bytes.Password).Decrypt(bytes.Cipher, EnforcementMode.Warn).ShouldContain(Secret);
    }

    [Theory]
    [InlineData("1.9.12", "V2__")]
    [InlineData("1.6.9", "IV__")]
    [InlineData(null, "IV__")]
    public async Task DirectScriptPath_EnvelopeFollowsTheMachinesCachedAgentVersion(string agentVersion, string expectedPrefix)
    {
        var bytes = await DispatchAndReadSensitiveFileAsync(agentVersion, calamari: false);

        Encoding.ASCII.GetString(bytes.Cipher, 0, 4).ShouldBe(expectedPrefix);
        new CalamariDecryptor(bytes.Password).Decrypt(bytes.Cipher, EnforcementMode.Warn).ShouldContain(Secret);
    }

    [Fact]
    public async Task LocalServerCalamari_GetsV2_AndTheRealCalamariDecryptorReadsItEvenWhenLegacyIsRefused()
    {
        byte[] cipher = null;
        string password = null;
        var runner = new Mock<ILocalProcessRunner>();

        runner.Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<SensitiveValueMasker>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<ScriptOutputSink>()))
            .Callback<string, string, string, CancellationToken, TimeSpan?, SensitiveValueMasker, Dictionary<string, string>, ScriptOutputSink>((_, args, dir, _, _, _, env, _) =>
            {
                cipher = File.ReadAllBytes(Path.Combine(dir, "sensitiveVariables.json"));
                // A server-local run delivers the password in the environment, never in the script or argv.
                File.ReadAllText(Directory.GetFiles(dir, "*.sh").Concat(Directory.GetFiles(dir, "*.ps1")).Single()).ShouldNotContain(env["SQUID_CALAMARI_SENSITIVE_PASSWORD"]);
                password = env["SQUID_CALAMARI_SENSITIVE_PASSWORD"];
            })
            .ReturnsAsync(new ScriptExecutionResult { Success = true });

        var strategy = new LocalProcessExecutionStrategy(new CalamariPayloadBuilder(new Mock<IYamlNuGetPacker>().Object), runner.Object);

        await strategy.ExecuteScriptAsync(Request(null, calamari: true, syntax: ScriptSyntax.Bash), CancellationToken.None);

        cipher.ShouldNotBeNull();
        Encoding.ASCII.GetString(cipher, 0, 4).ShouldBe("V2__");
        new CalamariDecryptor(password).Decrypt(cipher, EnforcementMode.Strict).ShouldContain(Secret);
    }

    private async Task<(byte[] Cipher, string Password)> DispatchAndReadSensitiveFileAsync(string agentVersion, bool calamari)
    {
        var machine = new Machine { Id = 4242, Name = "agent", Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-s08","Thumbprint":"AABBCCDD"}""" };

        if (agentVersion != null)
            _cache.Store(machine.Id, new Dictionary<string, string>(), agentVersion);

        var strategy = BuildStrategy();

        await strategy.ExecuteScriptAsync(Request(machine, calamari), CancellationToken.None);

        var file = _started.Single().Files.Single(f => f.Name == "sensitiveVariables.json");
        byte[] cipher = null;

        await file.Contents.Receiver().ReadAsync(async (stream, token) =>
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, token);
            cipher = copy.ToArray();
        }, CancellationToken.None);

        return (cipher, file.EncryptionPassword);
    }

    private HalibutMachineExecutionStrategy BuildStrategy()
    {
        var script = new Mock<IAsyncScriptService>();
        var ticket = new ScriptTicket("t");

        script.Setup(s => s.StartScriptAsync(It.IsAny<StartScriptCommand>())).Callback<StartScriptCommand>(c => _started.Add(c))
            .ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Running, 0, new List<ProcessOutput>(), 0));
        script.Setup(s => s.GetStatusAsync(It.IsAny<ScriptStatusRequest>())).ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Complete, 0, new List<ProcessOutput>(), 0));
        script.Setup(s => s.CompleteScriptAsync(It.IsAny<CompleteScriptCommand>())).ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Complete, 0, new List<ProcessOutput>(), 0));
        _factory.Setup(f => f.CreateClient(It.IsAny<ServiceEndPoint>())).Returns(script.Object);

        return new HalibutMachineExecutionStrategy(_factory.Object, new CalamariPayloadBuilder(new Mock<IYamlNuGetPacker>().Object), new HalibutScriptObserver(), new HalibutSetting(), capabilitiesCache: _cache);
    }

    private static ScriptExecutionRequest Request(Machine machine, bool calamari, ScriptSyntax syntax = ScriptSyntax.PowerShell) => new()
    {
        Machine = machine,
        ScriptBody = "echo hi",
        CalamariCommand = calamari ? "calamari-run-script" : null,
        ExecutionMode = calamari ? ExecutionMode.PackagedPayload : ExecutionMode.DirectScript,
        ReleaseVersion = "1.0.0",
        Syntax = syntax,
        Variables = new List<VariableDto> { new() { Name = "Token", Value = Secret, IsSensitive = true } }
    };
}
