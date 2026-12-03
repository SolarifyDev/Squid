using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Ssh;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Real Postgres + a REAL OpenSSH daemon (<see cref="LocalSshd"/>): host-key trust on first use for SSH targets that pin no fingerprint,
/// the unchanged behaviour of targets that do, the learn race, and what the deploy puts on the remote host (file modes, hostile paths).
/// Tier: high fidelity — the production strategy, factory, store and DI wiring against a real sshd, the real SFTP subsystem and a real shell.
/// </summary>
public class IntegrationSshHostKeyTrust : TestBase
{
    private const int SpaceId = 893;

    public IntegrationSshHostKeyTrust() : base("SshHostKeyTrust", "squid_it_ssh_hostkey")
    {
    }

    // ── trust on first use ────────────────────────────────────────────────

    [Fact]
    public async Task FirstDeploy_WithNoFingerprint_RecordsThePresentedHostKey_AndSaysSo()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);

        var result = await DeployAsync(machineId, sshd, "echo deployed").ConfigureAwait(false);

        result.Success.ShouldBeTrue(string.Join("\n", result.LogLines.Concat(result.StderrLines)));
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(sshd.HostKeyFingerprint);
        result.LogLines.ShouldContain(l => l.Contains("trusted") && l.Contains(sshd.HostKeyFingerprint) && l.Contains("first use"), "the deployment log must say a host key was learned");
        result.LogLines.ShouldContain("deployed");
    }

    [Fact]
    public async Task LaterDeploys_AfterTheKeyWasLearned_SucceedSilently_AndLeaveTheEndpointAlone()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: string.Empty).ConfigureAwait(false);
        await DeployAsync(machineId, sshd, "true").ConfigureAwait(false);
        var endpointAfterFirst = await StoredEndpointAsync(machineId).ConfigureAwait(false);

        var second = await DeployAsync(machineId, sshd, "echo again").ConfigureAwait(false);

        second.Success.ShouldBeTrue(string.Join("\n", second.LogLines.Concat(second.StderrLines)));
        second.LogLines.ShouldNotContain(l => l.Contains("first use"));
        (await StoredEndpointAsync(machineId).ConfigureAwait(false)).ShouldBe(endpointAfterFirst);
    }

    [Fact]
    public async Task ChangedHostKey_AfterLearning_IsRefused_NothingRuns_AndTheMessageSaysHowToAcceptARotation()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);
        await DeployAsync(machineId, sshd, "true").ConfigureAwait(false);
        var learned = sshd.HostKeyFingerprint;
        var marker = Path.Combine(sshd.RemoteRoot, "must-not-exist");

        sshd.RotateHostKey();
        var result = await DeployAsync(machineId, sshd, $"touch '{marker}'").ConfigureAwait(false);

        result.Success.ShouldBeFalse();
        var message = string.Join("\n", result.LogLines.Concat(result.StderrLines));
        message.ShouldContain("host key mismatch");
        message.ShouldContain(learned);
        message.ShouldContain(sshd.HostKeyFingerprint);
        message.ShouldContain("edit the target");
        File.Exists(marker).ShouldBeFalse("a refused host must not get the script");
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(learned, "a refusal never overwrites the pin");
    }

    [Fact]
    public async Task OperatorEdit_ToTheNewFingerprint_AcceptsALegitimateRotation()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);
        await DeployAsync(machineId, sshd, "true").ConfigureAwait(false);
        sshd.RotateHostKey();
        (await DeployAsync(machineId, sshd, "true").ConfigureAwait(false)).Success.ShouldBeFalse();

        await Run<IMachineService>(service => service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machineId, SpaceId = SpaceId, Fingerprint = sshd.HostKeyFingerprint }, CancellationToken.None)).ConfigureAwait(false);

        (await DeployAsync(machineId, sshd, "echo rotated").ConfigureAwait(false)).LogLines.ShouldContain("rotated");
    }

    [Fact]
    public async Task ConfiguredFingerprint_Matching_Deploys_AndNeverWritesTheEndpoint()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: sshd.HostKeyFingerprint).ConfigureAwait(false);
        var before = await StoredEndpointAsync(machineId).ConfigureAwait(false);

        var result = await DeployAsync(machineId, sshd, "echo ok").ConfigureAwait(false);

        result.Success.ShouldBeTrue();
        result.LogLines.ShouldNotContain(l => l.Contains("first use"));
        (await StoredEndpointAsync(machineId).ConfigureAwait(false)).ShouldBe(before);
    }

    [Fact]
    public async Task ConfiguredFingerprint_Wrong_IsRefused_WithTheConfiguredAndThePresentedKey()
    {
        using var sshd = LocalSshd.Start();
        const string wrong = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var machineId = await RegisterTargetAsync(sshd, fingerprint: wrong).ConfigureAwait(false);

        var result = await DeployAsync(machineId, sshd, "echo never").ConfigureAwait(false);

        result.Success.ShouldBeFalse();
        var message = string.Join("\n", result.LogLines.Concat(result.StderrLines));
        message.ShouldContain(wrong);
        message.ShouldContain(sshd.HostKeyFingerprint);
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(wrong);
    }

    [Fact]
    public async Task HealthCheck_OfATargetWithNoFingerprint_LearnsIt_AndRefusesAChangedKeyAfterwards()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);

        var first = await HealthCheckAsync(machineId).ConfigureAwait(false);

        first.Healthy.ShouldBeTrue(first.Detail);
        first.Detail.ShouldContain(sshd.HostKeyFingerprint);
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(sshd.HostKeyFingerprint);

        sshd.RotateHostKey();
        var second = await HealthCheckAsync(machineId).ConfigureAwait(false);

        second.Healthy.ShouldBeFalse();
        second.Detail.ShouldContain("host key mismatch");
    }

    // ── the learn race ────────────────────────────────────────────────────

    [Fact]
    public async Task ConcurrentFirstConnections_OneWrites_AndEveryOtherConnectionComparesAgainstIt()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);

        var learned = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ConnectAndReportLearnedAsync(machineId, sshd)))).ConfigureAwait(false);

        learned.Count(l => l != null).ShouldBe(1, "exactly one connection records the key; the rest see it already pinned");
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(sshd.HostKeyFingerprint);
    }

    [Fact]
    public async Task ConcurrentLearners_PresentingDifferentKeys_FirstWriterWins_AndTheRestGetTheWinnersKey()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);
        var candidates = Enumerable.Range(0, 12).Select(i => $"SHA256:candidate{i}").ToList();

        var results = await Task.WhenAll(candidates.Select(c => Task.Run(() => LearnAsync(machineId, c)))).ConfigureAwait(false);

        results.Count(r => r.Written).ShouldBe(1);
        var winner = results.Single(r => r.Written).Fingerprint;
        results.ShouldAllBe(r => r.Fingerprint == winner);
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe(winner);
    }

    [Fact]
    public async Task Learning_KeepsEveryOtherEndpointField_AndNeverOverwritesAnExistingPin()
    {
        var machineId = await InsertRawSshMachineAsync("""{"CommunicationStyle":"Ssh","Host":"h","Port":2222,"Fingerprint":null,"ProxyPassword":"SQUID_ENCRYPTED_V2:abc","FutureField":{"a":[1,2]}}""").ConfigureAwait(false);

        var first = await LearnAsync(machineId, "SHA256:first").ConfigureAwait(false);
        var second = await LearnAsync(machineId, "SHA256:second").ConfigureAwait(false);

        first.ShouldBe(new SshHostKeyLearnResult("SHA256:first", true));
        second.ShouldBe(new SshHostKeyLearnResult("SHA256:first", false));
        var endpoint = JsonNode.Parse(await StoredEndpointAsync(machineId).ConfigureAwait(false))!.AsObject();
        endpoint["Fingerprint"]!.GetValue<string>().ShouldBe("SHA256:first");
        endpoint["ProxyPassword"]!.GetValue<string>().ShouldBe("SQUID_ENCRYPTED_V2:abc");
        endpoint["Port"]!.GetValue<int>().ShouldBe(2222);
        endpoint["FutureField"]!["a"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public async Task Learning_HonoursAnyKeyCasing_OfTheStoredFingerprintProperty()
    {
        var machineId = await InsertRawSshMachineAsync("""{"CommunicationStyle":"Ssh","Host":"h","fingerprint":""}""").ConfigureAwait(false);

        (await LearnAsync(machineId, "SHA256:x").ConfigureAwait(false)).Written.ShouldBeTrue();

        var endpoint = JsonNode.Parse(await StoredEndpointAsync(machineId).ConfigureAwait(false))!.AsObject();
        endpoint.Count(p => string.Equals(p.Key, "fingerprint", StringComparison.OrdinalIgnoreCase)).ShouldBe(1, "no second, differently cased property");
        (await StoredFingerprintAsync(machineId).ConfigureAwait(false)).ShouldBe("SHA256:x");
    }

    // ── what lands on the remote host ─────────────────────────────────────

    [Fact]
    public async Task RemoteWorkDirectory_Script_AndUploadedFiles_AreOwnerOnly()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: sshd.HostKeyFingerprint).ConfigureAwait(false);
        var files = new DeploymentFileCollection(new[] { DeploymentFile.Asset("sensitiveVariables.json", Encoding.UTF8.GetBytes("{\"secret\":\"s3cr3t\"}")), DeploymentFile.Asset("content/values.yaml", Encoding.UTF8.GetBytes("a: b")) });

        var result = await DeployAsync(machineId, sshd, "umask; ls -ld .; ls -l script.sh sensitiveVariables.json content/values.yaml", files).ConfigureAwait(false);

        result.Success.ShouldBeTrue(string.Join("\n", result.LogLines.Concat(result.StderrLines)));
        ModeOf(result, " .").ShouldBe("drwx------");
        ModeOf(result, "script.sh").ShouldBe("-rwx------");
        ModeOf(result, "sensitiveVariables.json").ShouldBe("-rw-------");
        ModeOf(result, "content/values.yaml").ShouldBe("-rw-------");
    }

    [Fact]
    public async Task HostileRemoteWorkingDirectory_StaysLiteral_NothingInItIsExecuted()
    {
        using var sshd = LocalSshd.Start();
        var pwned = Path.Combine(sshd.RemoteRoot, "pwned");
        var hostile = Path.Combine(sshd.RemoteRoot, $"it's a $HOME \"q\" `touch {pwned}` $(touch {pwned}) ; touch {pwned} ; &x");
        var machineId = await RegisterTargetAsync(sshd, fingerprint: sshd.HostKeyFingerprint, remoteWorkingDirectory: hostile).ConfigureAwait(false);

        var result = await DeployAsync(machineId, sshd, "echo in-hostile-dir; pwd").ConfigureAwait(false);

        result.Success.ShouldBeTrue(string.Join("\n", result.LogLines.Concat(result.StderrLines)));
        result.LogLines.ShouldContain("in-hostile-dir");
        File.Exists(pwned).ShouldBeFalse("a value in the directory name must never run as a command");
        result.LogLines.Last(l => l.StartsWith('/')).ShouldContain("it's a $HOME \"q\"");
        Directory.GetDirectories(sshd.RemoteRoot).ShouldContain(d => Path.GetFileName(d).StartsWith("it's a $HOME"));
    }

    [Fact]
    public async Task CancellingADeploy_StillKillsTheRemoteProcessesOfItsWorkDirectory_AndRemovesIt()
    {
        using var sshd = LocalSshd.Start();
        var machineId = await RegisterTargetAsync(sshd, fingerprint: sshd.HostKeyFingerprint).ConfigureAwait(false);
        using var cts = new CancellationTokenSource();

        // A straggler that outlives the SSH session (nohup) and carries the work directory in its command line (as $0): only the kill can stop it. (The script's own process line carries no path: the shell execs the last command of `cd && bash`.)
        var deploy = DeployAsync(machineId, sshd, "nohup sh -c 'sleep 60; true' \"$PWD\" >/dev/null 2>&1 &\necho started; sleep 30", ct: cts.Token);
        await WaitForRemoteProcessesAsync(sshd.RemoteRoot, atLeast: 1).ConfigureAwait(false);
        (await RemoteProcessCountAsync(sshd.RemoteRoot).ConfigureAwait(false)).ShouldBeGreaterThan(0, "the straggler must be running before the cancel");
        cts.Cancel();

        try
        {
            await Should.ThrowAsync<OperationCanceledException>(() => deploy).ConfigureAwait(false);
            (await RemoteProcessCountAsync(sshd.RemoteRoot).ConfigureAwait(false)).ShouldBe(0, "the kill of the work directory's processes must still find them after the paths were quoted");
            Directory.GetDirectories(Path.Combine(sshd.RemoteRoot, "squid", "Work")).ShouldBeEmpty("the work directory is removed on cancellation");
        }
        finally
        {
            await KillRemoteProcessesAsync(sshd.RemoteRoot).ConfigureAwait(false);
        }
    }

    // ── legacy servers keep working ───────────────────────────────────────

    [Theory]
    [InlineData("Ciphers chacha20-poly1305@openssh.com")]
    [InlineData("Ciphers aes256-gcm@openssh.com")]
    [InlineData("Ciphers aes128-ctr\nMACs hmac-sha2-256")]
    [InlineData("Ciphers aes128-ctr\nMACs hmac-sha1")]
    [InlineData("Ciphers aes128-cbc\nMACs hmac-sha1")]
    [InlineData("KexAlgorithms diffie-hellman-group14-sha1\nCiphers aes128-ctr\nMACs hmac-sha1")]
    public async Task EveryAlgorithmTheClientStillOffers_StillConnects_AndTransfersFiles(string serverConfig)
    {
        using var sshd = LocalSshd.Start(serverConfig);

        var machineId = await RegisterTargetAsync(sshd, fingerprint: null).ConfigureAwait(false);
        var payload = new byte[2 * 1024 * 1024];
        new Random(7).NextBytes(payload);
        var files = new DeploymentFileCollection(new[] { DeploymentFile.Asset("big.bin", payload) });

        var result = await DeployAsync(machineId, sshd, "wc -c < big.bin", files).ConfigureAwait(false);

        result.Success.ShouldBeTrue($"{serverConfig}: {string.Join("\n", result.LogLines.Concat(result.StderrLines))}");
        result.LogLines.ShouldContain(l => l.Trim() == payload.Length.ToString());
    }

    [Fact]
    public async Task AgainstAServerOfferingBoth_AModernCipherAndKex_AreNegotiated_NotALegacyOne()
    {
        using var sshd = LocalSshd.Start();

        var negotiated = await NegotiatedAsync(sshd).ConfigureAwait(false);

        negotiated.Cipher.ShouldBeOneOf("chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes128-gcm@openssh.com");
        negotiated.Kex.ShouldNotBeOneOf("diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1");
    }

    [Theory]
    [InlineData("aes128-cbc", "hmac-sha1")]
    [InlineData("aes128-ctr", "hmac-sha1")]
    [InlineData("aes256-ctr", "hmac-sha2-256")]
    public async Task AServerOnlyOfferingALegacyAlgorithm_IsNegotiatedWithExactlyThat(string cipher, string mac)
    {
        using var sshd = LocalSshd.Start($"Ciphers {cipher}\nMACs {mac}");

        var negotiated = await NegotiatedAsync(sshd).ConfigureAwait(false);

        negotiated.Cipher.ShouldBe(cipher);
        negotiated.Mac.ShouldBe(mac);
    }

    // ── helpers ───────────────────────────────────────────────────────────

    private static string ModeOf(ScriptExecutionResult result, string name)
    {
        var line = result.LogLines.Single(l => l.TrimEnd().EndsWith(name, StringComparison.Ordinal) && (l.StartsWith('d') || l.StartsWith('-')));

        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('@', '+', '.');
    }

    private async Task<int> RegisterTargetAsync(LocalSshd sshd, string fingerprint, string remoteWorkingDirectory = null)
    {
        var accountId = await Run<IDeploymentAccountService, int>(async accounts => (await accounts.CreateAsync(new CreateDeploymentAccountCommand
        {
            SpaceId = SpaceId, Name = $"ssh-{Guid.NewGuid():N}", AccountType = AccountType.SshKeyPair,
            Credentials = JsonSerializer.SerializeToElement(new SshKeyPairCredentials { Username = sshd.Username, PrivateKeyFile = sshd.PrivateKey })
        }, CancellationToken.None).ConfigureAwait(false)).DeploymentAccount.Id).ConfigureAwait(false);

        return await Run<IMachineRegistrationService, int>(async registration => (await registration.RegisterSshAsync(new RegisterSshCommand
        {
            MachineName = $"ssh-{Guid.NewGuid():N}"[..20], SpaceId = SpaceId, Roles = new List<string> { "web" }, EnvironmentIds = new List<int>(),
            Host = sshd.Host, Port = sshd.Port, Fingerprint = fingerprint, RemoteWorkingDirectory = remoteWorkingDirectory ?? Path.Combine(sshd.RemoteRoot, "squid"),
            ResourceReferences = new List<EndpointResourceReference> { new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        }).ConfigureAwait(false)).MachineId).ConfigureAwait(false);
    }

    // The same path the pipeline takes: the machine, its real endpoint variables (host, port, fingerprint, account), the production strategy.
    private async Task<ScriptExecutionResult> DeployAsync(int machineId, LocalSshd sshd, string script, DeploymentFileCollection files = null, CancellationToken ct = default)
    {
        return await InScopeAsync(async scope =>
        {
            var strategy = scope.Resolve<SshExecutionStrategy>();
            var contributor = scope.Resolve<SshEndpointVariableContributor>();
            var machine = await scope.Resolve<IMachineDataProvider>().GetMachinesByIdAsync(machineId, CancellationToken.None).ConfigureAwait(false);
            var context = await scope.Resolve<IEndpointContextBuilder>().BuildAsync(machine, contributor, CancellationToken.None).ConfigureAwait(false);

            return await strategy.ExecuteScriptAsync(new ScriptExecutionRequest
            {
                ScriptBody = script, Syntax = ScriptSyntax.Bash, Machine = machine, Variables = contributor.ContributeVariables(context), ServerTaskId = Random.Shared.Next(1000, 900000),
                DeploymentFiles = files ?? DeploymentFileCollection.Empty, Timeout = TimeSpan.FromSeconds(60)
            }, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task<(bool Healthy, string Detail)> HealthCheckAsync(int machineId)
    {
        return await InScopeAsync(async scope =>
        {
            var machine = await scope.Resolve<IMachineDataProvider>().GetMachinesByIdAsync(machineId, CancellationToken.None).ConfigureAwait(false);
            var result = await scope.Resolve<SshHealthCheckStrategy>().CheckHealthAsync(machine, new MachineConnectivityPolicyDto(), CancellationToken.None).ConfigureAwait(false);

            return (result.Healthy, result.Detail);
        }).ConfigureAwait(false);
    }

    private async Task<(string Cipher, string Kex, string Mac)> NegotiatedAsync(LocalSshd sshd)
    {
        var info = new SshConnectionInfo(sshd.Host, sshd.Port, sshd.Username, sshd.PrivateKey, null, null, null, TimeSpan.FromSeconds(30));

        return await Run<ISshConnectionFactory, (string, string, string)>(factory =>
        {
            using var scope = factory.CreateScope(info);
            var connection = scope.GetSshClient().ConnectionInfo;

            return Task.FromResult((connection.CurrentServerEncryption, connection.CurrentKeyExchangeAlgorithm, connection.CurrentServerHmacAlgorithm));
        }).ConfigureAwait(false);
    }

    // The "remote" host is this machine, so the remote process table is ours: a process whose command line names the work directory.
    private static async Task<int> RemoteProcessCountAsync(string remoteRoot)
    {
        using var pgrep = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pgrep", new[] { "-f", remoteRoot }) { RedirectStandardOutput = true, UseShellExecute = false });
        var output = await pgrep!.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await pgrep.WaitForExitAsync().ConfigureAwait(false);

        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static async Task KillRemoteProcessesAsync(string remoteRoot)
    {
        using var pkill = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pkill", new[] { "-KILL", "-f", remoteRoot }) { UseShellExecute = false });
        await pkill!.WaitForExitAsync().ConfigureAwait(false);
    }

    private static async Task WaitForRemoteProcessesAsync(string remoteRoot, int atLeast)
    {
        for (var i = 0; i < 100 && await RemoteProcessCountAsync(remoteRoot).ConfigureAwait(false) < atLeast; i++)
            await Task.Delay(100).ConfigureAwait(false);
    }

    private async Task<T> InScopeAsync<T>(Func<ILifetimeScope, Task<T>> action)
    {
        await using var scope = CurrentScope.BeginLifetimeScope();

        return await action(scope).ConfigureAwait(false);
    }

    private async Task<string> ConnectAndReportLearnedAsync(int machineId, LocalSshd sshd)
    {
        var info = new SshConnectionInfo(sshd.Host, sshd.Port, sshd.Username, sshd.PrivateKey, null, null, null, TimeSpan.FromSeconds(30), MachineId: machineId);

        return await Run<ISshConnectionFactory, string>(factory =>
        {
            using var scope = factory.CreateScope(info);
            scope.GetSshClient();
            scope.GetSftpClient();

            return Task.FromResult(scope.LearnedHostKeyFingerprint);
        }).ConfigureAwait(false);
    }

    private Task<SshHostKeyLearnResult> LearnAsync(int machineId, string fingerprint) => Run<ISshHostKeyStore, SshHostKeyLearnResult>(store => store.LearnAsync(machineId, fingerprint, CancellationToken.None));

    private Task<string> StoredEndpointAsync(int machineId) => Run<IRepository, string>(r => r.QueryNoTracking<Machine>(m => m.Id == machineId).Select(m => m.Endpoint).SingleAsync());

    private async Task<string> StoredFingerprintAsync(int machineId) => JsonNode.Parse(await StoredEndpointAsync(machineId).ConfigureAwait(false))!.AsObject().Single(p => string.Equals(p.Key, "Fingerprint", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();

    private async Task<int> InsertRawSshMachineAsync(string endpointJson)
    {
        var machine = new Machine { SpaceId = SpaceId, Name = $"raw-{Guid.NewGuid():N}", Slug = $"raw-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]", Endpoint = endpointJson };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(machine).ConfigureAwait(false); await unitOfWork.SaveChangesAsync().ConfigureAwait(false); }).ConfigureAwait(false);

        return machine.Id;
    }
}
