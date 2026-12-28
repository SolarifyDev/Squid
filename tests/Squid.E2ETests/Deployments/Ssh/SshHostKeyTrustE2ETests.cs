using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Ssh;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Ssh;

/// <summary>
/// Host-key trust on first use and remote file modes against the REAL OpenSSH daemon in the fixture's Linux container (a different OpenSSH
/// and userland than the developer machine the integration suite also ran on): a target that pins no fingerprint learns it from its first
/// connection, an operator-typed fingerprint is strict (a changed key is refused), and the script left on the host is owner-only.
/// Soft-skips when Docker is unavailable, like its siblings. Runs in the e2e-k8s-pipeline workflow (Category=E2E).
/// </summary>
[Trait("Category", "E2E")]
[Collection(SshDeployPackageE2ECollection.Name)]
public class SshHostKeyTrustE2ETests
{
    private readonly SshDeployPackageE2EFixture _fixture;

    public SshHostKeyTrustE2ETests(SshDeployPackageE2EFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task TargetWithoutFingerprint_LearnsTheKey_RestrictsRemoteModes_AndRefusesAChangedKey()
    {
        if (!_fixture.DockerAvailable)
        {
            Console.WriteLine($"[SKIP] SSH host key trust e2e: {_fixture.SkipReason}");
            return;
        }

        var machineId = await RegisterTargetWithoutFingerprintAsync().ConfigureAwait(false);
        var files = new DeploymentFileCollection(new[] { DeploymentFile.Asset("sensitiveVariables.json", Encoding.UTF8.GetBytes("{\"k\":\"v\"}")) });

        var first = await ExecuteAsync(machineId, "ls -l script.sh sensitiveVariables.json", files).ConfigureAwait(false);

        first.Success.ShouldBeTrue(string.Join("\n", first.LogLines.Concat(first.StderrLines)));
        SshHostKeyPolicy.Decide(await StoredFingerprintAsync(machineId).ConfigureAwait(false), _fixture.Fingerprint).ShouldBe(SshHostKeyVerdict.Trusted, "the key the container presented was learned");
        first.LogLines.ShouldContain(l => l.Contains("first use"));
        ModeOf(first, "script.sh").ShouldBe("-rwx------");

        await SetStoredFingerprintAsync(machineId, "SHA256:" + new string('A', 43)).ConfigureAwait(false);
        var refused = await ExecuteAsync(machineId, "echo must-not-run", files).ConfigureAwait(false);

        refused.Success.ShouldBeFalse("the operator-typed fingerprint is strict");
        string.Join("\n", refused.LogLines.Concat(refused.StderrLines)).ShouldContain("host key mismatch");
        refused.LogLines.ShouldNotContain("must-not-run");
    }

    [Fact]
    public async Task APrivateFile_IsReadableByTheDeployingAccountAlone_AndIsGoneAfterTheScript()
    {
        if (!_fixture.DockerAvailable)
        {
            Console.WriteLine($"[SKIP] SSH private file e2e: {_fixture.SkipReason}");
            return;
        }

        var machineId = await RegisterTargetWithoutFingerprintAsync().ConfigureAwait(false);
        var files = new DeploymentFileCollection([DeploymentFile.Asset("private.txt", "TOKEN czNjcmV0\n"u8.ToArray()) with { IsPrivate = true }, DeploymentFile.Asset("plain.txt", "x"u8.ToArray())]);

        var run = await ExecuteAsync(machineId, "ls -l private.txt plain.txt; cat private.txt; echo \"folder=$PWD\"", files).ConfigureAwait(false);

        run.Success.ShouldBeTrue(string.Join("\n", run.LogLines.Concat(run.StderrLines)));
        ModeOf(run, "private.txt").ShouldBe("-rw-------");
        ModeOf(run, "plain.txt").ShouldBe("-rw-r--r--", "a file that is not private keeps the server's default permissions, as before");
        run.LogLines.ShouldContain("TOKEN czNjcmV0", "the content arrives whole although the file was restricted before it was sent");

        var folder = run.LogLines.Single(l => l.StartsWith("folder=", StringComparison.Ordinal))["folder=".Length..];
        var after = await ExecuteAsync(machineId, $"test ! -e '{folder}/private.txt' && echo gone", DeploymentFileCollection.Empty).ConfigureAwait(false);

        after.LogLines.ShouldContain("gone", "the working folder is removed with the file in it");
    }

    private static string ModeOf(ScriptExecutionResult result, string name)
    {
        var line = result.LogLines.Single(l => l.TrimEnd().EndsWith(name, StringComparison.Ordinal) && (l.StartsWith('d') || l.StartsWith('-')));

        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('@', '+', '.');
    }

    private async Task<int> RegisterTargetWithoutFingerprintAsync()
    {
        var accountId = await _fixture.Run<IDeploymentAccountService, int>(async accounts => (await accounts.CreateAsync(new CreateDeploymentAccountCommand
        {
            SpaceId = 1, Name = $"ssh-tofu-{Guid.NewGuid():N}"[..20], AccountType = AccountType.UsernamePassword,
            Credentials = JsonSerializer.SerializeToElement(new { username = SshDeployPackageE2EFixture.SshUser, password = SshDeployPackageE2EFixture.SshPassword }),
            EnvironmentIds = new List<int> { _fixture.EnvironmentId }
        }, CancellationToken.None).ConfigureAwait(false)).DeploymentAccount.Id).ConfigureAwait(false);

        return await _fixture.Run<IMachineRegistrationService, int>(async registration => (await registration.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = $"ssh-tofu-{Guid.NewGuid():N}"[..20], SpaceId = 1, Roles = new List<string> { "ssh-tofu" }, EnvironmentIds = new List<int> { _fixture.EnvironmentId },
            Host = "127.0.0.1", Port = _fixture.HostPort, Fingerprint = null, RemoteWorkingDirectory = SshDeployPackageE2EFixture.RemoteWorkDir + "/tofu",
            ResourceReferences = new List<EndpointResourceReference> { new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        }).ConfigureAwait(false)).MachineId).ConfigureAwait(false);
    }

    private async Task<ScriptExecutionResult> ExecuteAsync(int machineId, string script, DeploymentFileCollection files)
    {
        await using var scope = _fixture.LifetimeScope.BeginLifetimeScope();
        var contributor = scope.Resolve<SshEndpointVariableContributor>();
        var machine = await scope.Resolve<IMachineDataProvider>().GetMachinesByIdAsync(machineId, CancellationToken.None).ConfigureAwait(false);
        var context = await scope.Resolve<IEndpointContextBuilder>().BuildAsync(machine, contributor, CancellationToken.None).ConfigureAwait(false);

        return await scope.Resolve<SshExecutionStrategy>().ExecuteScriptAsync(new ScriptExecutionRequest
        {
            ScriptBody = script, Syntax = ScriptSyntax.Bash, Machine = machine, Variables = contributor.ContributeVariables(context), ServerTaskId = Random.Shared.Next(1000, 900000),
            DeploymentFiles = files, Timeout = TimeSpan.FromSeconds(60)
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<string> StoredFingerprintAsync(int machineId)
    {
        var json = await _fixture.Run<IRepository, string>(r => r.QueryNoTracking<Machine>(m => m.Id == machineId).Select(m => m.Endpoint).SingleAsync()).ConfigureAwait(false);

        return JsonNode.Parse(json)!["LearnedFingerprint"]?.GetValue<string>();
    }

    private async Task SetStoredFingerprintAsync(int machineId, string fingerprint)
    {
        await _fixture.Run<IMachineService>(service => service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machineId, SpaceId = 1, Fingerprint = fingerprint }, CancellationToken.None)).ConfigureAwait(false);
    }
}
