using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using MockQueryable;
using Moq;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Rewrap;
using Squid.Core.Settings.Security;
using Squid.Message.Models.Deployments.Machine;
using Xunit;

namespace Squid.UnitTests.Services.Security;

[Collection(Squid.UnitTests.Support.GlobalStateSerialisedCollection.Name)]
public sealed class AtRestRewrapServiceTests
{
    [Fact]
    public async Task ExecuteAsync_WhenWriteFormatIsDefaultV2_SkipsWithoutTouchingTargets()
    {
        var setting = BuildSetting(writeFormat: null);
        var target = new Mock<IAtRestRewrapTarget>();
        var service = new AtRestRewrapService(setting, new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => [target.Object]));

        var summary = await service.ExecuteAsync();

        summary.Skipped.ShouldBeTrue();
        summary.Targets.ShouldBeEmpty();
        target.Verify(t => t.RewrapAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("V2", false)]
    [InlineData("V3", true)]
    public async Task ExecuteAsync_MfaRotatesInAllFormats_OrdinaryTargetsFollowGlobalFormat(string writeFormat, bool rotateOrdinary)
    {
        var setting = BuildSetting(writeFormat);
        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<UserAccountMfa>(null))
            .Returns(Array.Empty<UserAccountMfa>().AsQueryable().BuildMock());
        var mfa = new UserAccountMfaRewrapTarget(repository.Object, new VariableEncryptionService(setting));
        var ordinary = new Mock<IAtRestRewrapTarget>();
        ordinary.SetupGet(t => t.Name).Returns("ordinary");
        ordinary.Setup(t => t.RewrapAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AtRestRewrapTargetResult("ordinary", 0, 0));
        var service = new AtRestRewrapService(setting, new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => [ordinary.Object, mfa]));

        var summary = await service.ExecuteAsync();

        summary.Skipped.ShouldBeFalse();
        summary.Targets.Count.ShouldBe(rotateOrdinary ? 2 : 1);
        summary.Targets.Single(t => t.TargetName == mfa.Name).FailedCount.ShouldBe(0);
        ordinary.Verify(t => t.RewrapAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            rotateOrdinary ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task ExecuteAsync_DefaultFormatWithoutMasterKey_LeavesProviderAndTargetsUnresolved()
    {
        var setting = new SecuritySetting(new ConfigurationBuilder().Build());
        var provider = new Lazy<IMasterKeyProvider>(() => new ConfigurationMasterKeyProvider(setting));
        var targets = new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => []);
        var rewrapLock = new Mock<IAtRestRewrapLock>(MockBehavior.Strict);

        var summary = await new AtRestRewrapService(setting, targets, rewrapLock.Object, provider).ExecuteAsync();

        summary.Skipped.ShouldBeTrue();
        summary.Targets.ShouldBeEmpty();
        provider.IsValueCreated.ShouldBeFalse();
        targets.IsValueCreated.ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WhenWriteFormatIsV3AndActiveKeyIsWeakUnderWarn_SkipsWithoutTouchingTargets()
    {
        var envVar = VariableEncryptionService.EnforcementEnvVar;
        var prior = System.Environment.GetEnvironmentVariable(envVar);
        System.Environment.SetEnvironmentVariable(envVar, "warn");
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }),
                    ["Security:VariableEncryption:WriteFormat"] = "V3"
                })
                .Build();
            var setting = new SecuritySetting(config);
            var target = new Mock<IAtRestRewrapTarget>();
            var service = new AtRestRewrapService(
                setting,
                new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => [target.Object]),
                rewrapLock: null,
                masterKeyProvider: new Lazy<IMasterKeyProvider>(() => new ConfigurationMasterKeyProvider(setting)));

            var summary = await service.ExecuteAsync();

            summary.Skipped.ShouldBeTrue();
            summary.Targets.ShouldBeEmpty();
            target.Verify(t => t.RewrapAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, prior);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("V3")]
    public async Task ExecuteAsync_WhenClusterLockAlreadyHeld_SkipsWithoutTouchingTargets(string writeFormat)
    {
        var setting = BuildSetting(writeFormat);
        var target = new Mock<IAtRestRewrapTarget>();
        var rewrapLock = new Mock<IAtRestRewrapLock>();
        rewrapLock.Setup(l => l.TryAcquireAsync(It.IsAny<CancellationToken>())).ReturnsAsync((IAsyncDisposable)null);

        var service = new AtRestRewrapService(setting, new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => [target.Object]), rewrapLock.Object);

        var summary = await service.ExecuteAsync();

        summary.Skipped.ShouldBeTrue();
        summary.Targets.ShouldBeEmpty();
        rewrapLock.Verify(l => l.TryAcquireAsync(It.IsAny<CancellationToken>()), Times.Once);
        target.Verify(t => t.RewrapAsync(It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VariableRewrap_RespectsMaxVariablesPerRunRowBudget()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "A1", IsSensitive = true, Value = v2Service.Encrypt("v1", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 2, VariableSetId = 10, Name = "A2", IsSensitive = true, Value = v2Service.Encrypt("v2", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 3, VariableSetId = 20, Name = "B1", IsSensitive = true, Value = v2Service.Encrypt("v3", new EncryptionContext(EncryptionPurposes.Variable, 20)) }
        };

        var setting = BuildSetting(writeFormat: "V3", maxVariablesPerRun: 2);
        var harness = new VariableRewrapHarness(store, v3Service, setting: setting);

        var first = await harness.Target.RewrapAsync(maxBatches: 50, batchDelay: TimeSpan.Zero);

        first.RewrappedCount.ShouldBe(2);
        first.RemainingCount.ShouldBe(1);
        v3Service.IsCurrentFormatAndKey(store[0].Value).ShouldBeTrue();
        v3Service.IsCurrentFormatAndKey(store[1].Value).ShouldBeTrue();
        v3Service.IsCurrentFormatAndKey(store[2].Value).ShouldBeFalse("row budget stopped before set 20");
    }

    [Fact]
    public async Task VariableRewrap_EnforcesRowBudgetInsideSingleLargeVariableSet_ConvergesAcrossRuns()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = Enumerable.Range(1, 5)
            .Select(i => new Variable
            {
                Id = i,
                VariableSetId = 10,
                Name = $"Secret{i}",
                IsSensitive = true,
                Value = v2Service.Encrypt($"val-{i}", new EncryptionContext(EncryptionPurposes.Variable, 10))
            })
            .ToList();

        var setting = BuildSetting(writeFormat: "V3", maxVariablesPerRun: 2);
        var harness = new VariableRewrapHarness(store, v3Service, setting: setting);

        var run1 = await harness.Target.RewrapAsync(maxBatches: 50, batchDelay: TimeSpan.Zero);
        run1.RewrappedCount.ShouldBe(2);
        run1.RemainingCount.ShouldBe(3);

        var run2 = await harness.Target.RewrapAsync(maxBatches: 50, batchDelay: TimeSpan.Zero);
        run2.RewrappedCount.ShouldBe(2);
        run2.RemainingCount.ShouldBe(1);

        var run3 = await harness.Target.RewrapAsync(maxBatches: 50, batchDelay: TimeSpan.Zero);
        run3.RewrappedCount.ShouldBe(1);
        run3.RemainingCount.ShouldBe(0);

        store.ShouldAllBe(v => v3Service.IsCurrentFormatAndKey(v.Value));
        for (var i = 0; i < 5; i++)
            v3Service.Decrypt(store[i].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe($"val-{i + 1}");
    }

    [Fact]
    public async Task ProtectorColumnRewrap_CapsUnreadableRowsAtMaxBatches()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var lostKey = VariableEncryptionServiceB10Tests.GetTestMasterKey(99);
        var lostKeyService = MakeService(lostKey, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = Enumerable.Range(1, 5)
            .Select(i => new DeploymentAccount
            {
                Id = i,
                Name = $"Acc{i}",
                Credentials = lostKeyService.Encrypt($"bad-{i}", DeploymentAccountDataProvider.CredentialsContext)
            })
            .ToList();

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<DeploymentAccount>(It.IsAny<Expression<Func<DeploymentAccount, bool>>>()))
            .Returns((Expression<Func<DeploymentAccount, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? store.ToList() : store.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        var target = new AccountAtRestRewrapTarget(repository.Object, v3Service);
        var result = await target.RewrapAsync(maxBatches: 2, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(0);
        result.FailedCount.ShouldBe(2, customMessage: "unreadable rows must count against the per-run cap so corrupt tables never scan unboundedly");
        result.RemainingCount.ShouldBe(5);
    }

    [Fact]
    public async Task DeploymentActionPropertyRewrap_KeysetPagination_DoesNotSkipNextRowAfterConcurrentUpgrade()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");
        var secretKeys = SecretActionProperties.Keys.Take(2).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var keyA = secretKeys[0];
        var keyB = secretKeys.Count > 1 ? secretKeys[1] : secretKeys[0];

        var store = new List<DeploymentActionProperty>
        {
            new() { ActionId = 1, PropertyName = keyA, PropertyValue = v2Service.Encrypt("p1", SecretActionProperties.Context) },
            new() { ActionId = 2, PropertyName = keyA, PropertyValue = v2Service.Encrypt("p2", SecretActionProperties.Context) },
            new() { ActionId = 3, PropertyName = keyB, PropertyValue = v2Service.Encrypt("p3", SecretActionProperties.Context) }
        };
        var concurrentV3 = v3Service.Encrypt("p1-concurrent", SecretActionProperties.Context);
        var simulatedConcurrentUpgrade = false;

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<DeploymentActionProperty>(It.IsAny<Expression<Func<DeploymentActionProperty, bool>>>()))
            .Returns((Expression<Func<DeploymentActionProperty, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? store.ToList() : store.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });
        repository.Setup(r => r.ExecuteUpdateAsync(
                It.IsAny<Expression<Func<DeploymentActionProperty, bool>>>(),
                It.IsAny<Expression<Func<SetPropertyCalls<DeploymentActionProperty>, SetPropertyCalls<DeploymentActionProperty>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                Expression<Func<DeploymentActionProperty, bool>> predicate,
                Expression<Func<SetPropertyCalls<DeploymentActionProperty>, SetPropertyCalls<DeploymentActionProperty>>> setters,
                CancellationToken _) =>
            {
                // On the first row, simulate a concurrent user save upgrading it to V3 right before CAS.
                if (!simulatedConcurrentUpgrade)
                {
                    simulatedConcurrentUpgrade = true;
                    store[0].PropertyValue = concurrentV3;
                }

                var matching = store.Where(predicate.Compile()).ToList();
                var call = (MethodCallExpression)setters.Body;
                var newValue = Expression.Lambda<Func<string>>(call.Arguments[1]).Compile().Invoke();
                foreach (var row in matching) row.PropertyValue = newValue;
                return matching.Count;
            });

        var target = new DeploymentActionPropertyAtRestRewrapTarget(repository.Object, v3Service);
        var result = await target.RewrapAsync(maxBatches: 3, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(2);
        result.RemainingCount.ShouldBe(0);
        store[0].PropertyValue.ShouldBe(concurrentV3);
        v3Service.Decrypt(store[1].PropertyValue, SecretActionProperties.Context).ShouldBe("p2");
        v3Service.Decrypt(store[2].PropertyValue, SecretActionProperties.Context).ShouldBe("p3");
    }

    [Fact]
    public void MachineEndpointRewrap_DiscoversSecretStylesDynamically_AndTryRewrapUpgradesOnlySecrets()
    {
        MachineEndpointAtRestRewrapTarget.SecretCommunicationStyles.ShouldContain(nameof(Squid.Message.Enums.CommunicationStyle.Ssh));
        MachineEndpointAtRestRewrapTarget.SecretCommunicationStyles.ShouldContain(nameof(Squid.Message.Enums.CommunicationStyle.OpenClaw));
        MachineEndpointAtRestRewrapTarget.SecretCommunicationStyles.ShouldContain(nameof(Squid.Message.Enums.CommunicationStyle.KubernetesApi));
        MachineEndpointAtRestRewrapTarget.SecretCommunicationStyles.ShouldNotContain(nameof(Squid.Message.Enums.CommunicationStyle.TentaclePolling));
        MachineEndpointAtRestRewrapTarget.SecretCommunicationStyles.ShouldNotContain(nameof(Squid.Message.Enums.CommunicationStyle.KubernetesAgent));

        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var sshEndpoint = JsonSerializer.Serialize(new SshEndpointDto
        {
            CommunicationStyle = nameof(Squid.Message.Enums.CommunicationStyle.Ssh),
            Host = "ssh.example.internal",
            Port = 22,
            ProxyPassword = v2Service.Encrypt("ssh-proxy-pw", EndpointSecretFields.Context)
        });
        var openClawEndpoint = JsonSerializer.Serialize(new OpenClawEndpointDto
        {
            CommunicationStyle = nameof(Squid.Message.Enums.CommunicationStyle.OpenClaw),
            BaseUrl = "https://claw.example.internal",
            InlineGatewayToken = v2Service.Encrypt("gw-token", EndpointSecretFields.Context),
            InlineHooksToken = v2Service.Encrypt("hooks-token", EndpointSecretFields.Context)
        });
        var pollingEndpoint = JsonSerializer.Serialize(new TentaclePollingEndpointDto
        {
            CommunicationStyle = nameof(Squid.Message.Enums.CommunicationStyle.TentaclePolling),
            SubscriptionId = "poll://abc",
            Thumbprint = "DEADBEEF"
        });

        EndpointSecretFields.TryRewrap(sshEndpoint, typeof(SshEndpointDto), v3Service, out var updatedSshJson).ShouldBeTrue();
        var updatedSsh = JsonSerializer.Deserialize<SshEndpointDto>(updatedSshJson);
        updatedSsh.Host.ShouldBe("ssh.example.internal");
        updatedSsh.ProxyPassword.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        v3Service.Decrypt(updatedSsh.ProxyPassword, EndpointSecretFields.Context).ShouldBe("ssh-proxy-pw");
        EndpointSecretFields.TryRewrap(updatedSshJson, typeof(SshEndpointDto), v3Service, out _).ShouldBeFalse();

        EndpointSecretFields.TryRewrap(openClawEndpoint, typeof(OpenClawEndpointDto), v3Service, out var updatedClawJson).ShouldBeTrue();
        var updatedClaw = JsonSerializer.Deserialize<OpenClawEndpointDto>(updatedClawJson);
        updatedClaw.BaseUrl.ShouldBe("https://claw.example.internal");
        updatedClaw.InlineGatewayToken.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        updatedClaw.InlineHooksToken.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        v3Service.Decrypt(updatedClaw.InlineGatewayToken, EndpointSecretFields.Context).ShouldBe("gw-token");
        v3Service.Decrypt(updatedClaw.InlineHooksToken, EndpointSecretFields.Context).ShouldBe("hooks-token");

        EndpointSecretFields.TryRewrap(pollingEndpoint, typeof(TentaclePollingEndpointDto), v3Service, out var untouchedPolling).ShouldBeFalse();
        untouchedPolling.ShouldBe(pollingEndpoint);
    }

    [Fact]
    public async Task VariableRewrap_UpgradesV1V2AndRetiredKeyV3ToActiveV3_AndSecondRunIsNoOp()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var key1 = VariableEncryptionServiceB10Tests.GetTestMasterKey(40);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Key0Service = MakeKeyRingService(activeKeyId: 0, writeFormat: "V3", new Dictionary<int, byte[]> { [0] = key0 });
        var activeService = MakeKeyRingService(activeKeyId: 1, writeFormat: "V3", new Dictionary<int, byte[]> { [0] = key0, [1] = key1 });

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "V1Secret", IsSensitive = true, Value = VariableEncryptionServiceB10Tests.ConstructV1Envelope("secret-v1", 10, key0) },
            new() { Id = 2, VariableSetId = 10, Name = "V2Secret", IsSensitive = true, Value = v2Service.Encrypt("secret-v2", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 3, VariableSetId = 10, Name = "OldKeyV3", IsSensitive = true, Value = v3Key0Service.Encrypt("secret-old-v3", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 4, VariableSetId = 10, Name = "Plain", IsSensitive = false, Value = "plain-value" },
            new() { Id = 5, VariableSetId = 20, Name = "EmptySecret", IsSensitive = true, Value = "" }
        };

        var harness = new VariableRewrapHarness(store, activeService);
        var setting = BuildSetting(writeFormat: "V3", batchSize: 10, delayMs: 0);
        var job = new AtRestRewrapService(setting, new Lazy<IEnumerable<IAtRestRewrapTarget>>(() => [harness.Target]));

        var firstRun = await job.ExecuteAsync();

        firstRun.Skipped.ShouldBeFalse();
        firstRun.Targets.Single().RewrappedCount.ShouldBe(3);
        firstRun.Targets.Single().RemainingCount.ShouldBe(0);
        store.Take(3).ShouldAllBe(v => activeService.IsCurrentFormatAndKey(v.Value));
        activeService.Decrypt(store[0].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("secret-v1");
        activeService.Decrypt(store[1].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("secret-v2");
        activeService.Decrypt(store[2].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("secret-old-v3");
        store[3].Value.ShouldBe("plain-value");
        store[4].Value.ShouldBe("");

        // Second run must be an idempotent no-op.
        var secondRun = await job.ExecuteAsync();
        secondRun.Targets.Single().RewrappedCount.ShouldBe(0);
        secondRun.Targets.Single().RemainingCount.ShouldBe(0);
    }

    [Fact]
    public async Task VariableRewrap_ConcurrentUserSaveChangesRowBeforeUpdate_LosesNothing()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");
        var userNewCiphertext = v3Service.Encrypt("user-concurrent-edit", new EncryptionContext(EncryptionPurposes.Variable, 10));

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "Secret", IsSensitive = true, Value = v2Service.Encrypt("old-value", new EncryptionContext(EncryptionPurposes.Variable, 10)) }
        };

        var harness = new VariableRewrapHarness(store, v3Service, beforeCompareAndSet: () =>
        {
            // Simulate a concurrent writer replacing the stored ciphertext right before the CAS update.
            store[0].Value = userNewCiphertext;
        });

        var result = await harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(0, customMessage: "compare-and-set must not overwrite a concurrently updated value");
        result.RemainingCount.ShouldBe(0);
        store[0].Value.ShouldBe(userNewCiphertext);
        v3Service.Decrypt(store[0].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("user-concurrent-edit");
    }

    [Fact]
    public async Task VariableRewrap_CanBeCancelledMidRun_AndResumedToCompletion()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "S1", IsSensitive = true, Value = v2Service.Encrypt("val-1", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 2, VariableSetId = 20, Name = "S2", IsSensitive = true, Value = v2Service.Encrypt("val-2", new EncryptionContext(EncryptionPurposes.Variable, 20)) },
            new() { Id = 3, VariableSetId = 30, Name = "S3", IsSensitive = true, Value = v2Service.Encrypt("val-3", new EncryptionContext(EncryptionPurposes.Variable, 30)) }
        };

        using var cts = new CancellationTokenSource();
        var setsCompleted = 0;
        var harness = new VariableRewrapHarness(store, v3Service, afterSetCompleted: () =>
        {
            if (++setsCompleted == 1) cts.Cancel();
        });

        await Should.ThrowAsync<OperationCanceledException>(() =>
            harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero, cts.Token));

        v3Service.IsCurrentFormatAndKey(store[0].Value).ShouldBeTrue("first set committed before cancellation");
        v3Service.IsCurrentFormatAndKey(store[1].Value).ShouldBeFalse("remaining sets stopped on cancellation");

        // Resume with a fresh token: finishes the remaining 2 sets cleanly.
        var resumed = await harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero, CancellationToken.None);

        resumed.RewrappedCount.ShouldBe(2);
        resumed.RemainingCount.ShouldBe(0);
        store.ShouldAllBe(v => v3Service.IsCurrentFormatAndKey(v.Value));
        v3Service.Decrypt(store[0].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("val-1");
        v3Service.Decrypt(store[1].Value, new EncryptionContext(EncryptionPurposes.Variable, 20)).ShouldBe("val-2");
        v3Service.Decrypt(store[2].Value, new EncryptionContext(EncryptionPurposes.Variable, 30)).ShouldBe("val-3");
    }

    [Fact]
    public async Task VariableRewrap_CorruptRowDoesNotBlockHealthyRowsInSameOrLaterSets()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var lostKey = VariableEncryptionServiceB10Tests.GetTestMasterKey(99);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var lostKeyService = MakeService(lostKey, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "Corrupt", IsSensitive = true, Value = lostKeyService.Encrypt("unreadable", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 2, VariableSetId = 10, Name = "HealthySameSet", IsSensitive = true, Value = v2Service.Encrypt("same-set-ok", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 3, VariableSetId = 20, Name = "HealthyNextSet", IsSensitive = true, Value = v2Service.Encrypt("next-set-ok", new EncryptionContext(EncryptionPurposes.Variable, 20)) }
        };

        var harness = new VariableRewrapHarness(store, v3Service);

        var result = await harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(2);
        result.FailedCount.ShouldBe(1);
        result.RemainingCount.ShouldBe(1);
        v3Service.IsCurrentFormatAndKey(store[0].Value).ShouldBeFalse();
        v3Service.IsCurrentFormatAndKey(store[1].Value).ShouldBeTrue();
        v3Service.IsCurrentFormatAndKey(store[2].Value).ShouldBeTrue();
        v3Service.Decrypt(store[1].Value, new EncryptionContext(EncryptionPurposes.Variable, 10)).ShouldBe("same-set-ok");
        v3Service.Decrypt(store[2].Value, new EncryptionContext(EncryptionPurposes.Variable, 20)).ShouldBe("next-set-ok");
    }

    [Fact]
    public async Task VariableRewrap_DecryptsOutsideVariableSetLock_AndLocksOnlyForCompareAndSetWrites()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "Secret", IsSensitive = true, Value = v2Service.Encrypt("secret-val", new EncryptionContext(EncryptionPurposes.Variable, 10)) }
        };

        var events = new List<string>();
        var spyEncryption = new Mock<IVariableEncryptionService>();
        spyEncryption.Setup(e => e.GetCurrentEnvelopeSqlPrefixes()).Returns(() => v3Service.GetCurrentEnvelopeSqlPrefixes());
        spyEncryption.Setup(e => e.IsCurrentFormatAndKey(It.IsAny<string>())).Returns<string>(v => v3Service.IsCurrentFormatAndKey(v));
        spyEncryption.Setup(e => e.Decrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()))
            .Returns((string val, EncryptionContext ctx) =>
            {
                events.Add("decrypt");
                return v3Service.Decrypt(val, ctx);
            });
        spyEncryption.Setup(e => e.Encrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()))
            .Returns((string val, EncryptionContext ctx) =>
            {
                events.Add("encrypt");
                return v3Service.Encrypt(val, ctx);
            });

        var harness = new VariableRewrapHarness(store, spyEncryption.Object,
            onEnterLock: () => events.Add("lock-enter"),
            beforeCompareAndSet: () => events.Add("cas-update"));

        var result = await harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(1);
        events.ShouldBe(["decrypt", "encrypt", "lock-enter", "cas-update"]);
    }

    [Fact]
    public async Task VariableRewrap_CorruptRowInSet_CallsDecryptExactlyOncePerRowWithoutDoubleWork()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var lostKey = VariableEncryptionServiceB10Tests.GetTestMasterKey(99);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var lostKeyService = MakeService(lostKey, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");

        var store = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 10, Name = "Corrupt", IsSensitive = true, Value = lostKeyService.Encrypt("bad", new EncryptionContext(EncryptionPurposes.Variable, 10)) },
            new() { Id = 2, VariableSetId = 10, Name = "Healthy", IsSensitive = true, Value = v2Service.Encrypt("ok", new EncryptionContext(EncryptionPurposes.Variable, 10)) }
        };

        var decryptCalls = 0;
        var spyEncryption = new Mock<IVariableEncryptionService>();
        spyEncryption.Setup(e => e.GetCurrentEnvelopeSqlPrefixes()).Returns(() => v3Service.GetCurrentEnvelopeSqlPrefixes());
        spyEncryption.Setup(e => e.IsCurrentFormatAndKey(It.IsAny<string>())).Returns<string>(v => v3Service.IsCurrentFormatAndKey(v));
        spyEncryption.Setup(e => e.Decrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()))
            .Returns((string val, EncryptionContext ctx) =>
            {
                Interlocked.Increment(ref decryptCalls);
                return v3Service.Decrypt(val, ctx);
            });
        spyEncryption.Setup(e => e.Encrypt(It.IsAny<string>(), It.IsAny<EncryptionContext>()))
            .Returns((string val, EncryptionContext ctx) => v3Service.Encrypt(val, ctx));

        var harness = new VariableRewrapHarness(store, spyEncryption.Object);
        var result = await harness.Target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(1);
        result.FailedCount.ShouldBe(1);
        decryptCalls.ShouldBe(2, customMessage: "each row must be decrypted once (no batch + per-row double PBKDF2)");
    }

    [Fact]
    public async Task DeploymentActionPropertyRewrap_UpgradesEncryptedSecrets_LeavesReferencesAlone_AndIsolatesCorruptRows()
    {
        var key0 = VariableEncryptionServiceB10Tests.GetTestMasterKey(1);
        var lostKey = VariableEncryptionServiceB10Tests.GetTestMasterKey(99);
        var v2Service = MakeService(key0, writeFormat: "V2");
        var lostKeyService = MakeService(lostKey, writeFormat: "V2");
        var v3Service = MakeService(key0, writeFormat: "V3");
        var secretPropertyName = SecretActionProperties.Keys.First();

        var store = new List<DeploymentActionProperty>
        {
            new() { ActionId = 1, PropertyName = secretPropertyName, PropertyValue = lostKeyService.Encrypt("corrupt", SecretActionProperties.Context) },
            new() { ActionId = 2, PropertyName = secretPropertyName, PropertyValue = v2Service.Encrypt("step-secret", SecretActionProperties.Context) },
            new() { ActionId = 3, PropertyName = secretPropertyName, PropertyValue = "#{MyVariable}" },
            new() { ActionId = 4, PropertyName = "NonSecret.Property", PropertyValue = "plain-text" }
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<DeploymentActionProperty>(It.IsAny<Expression<Func<DeploymentActionProperty, bool>>>()))
            .Returns((Expression<Func<DeploymentActionProperty, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? store.ToList() : store.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });
        repository.Setup(r => r.ExecuteUpdateAsync(
                It.IsAny<Expression<Func<DeploymentActionProperty, bool>>>(),
                It.IsAny<Expression<Func<SetPropertyCalls<DeploymentActionProperty>, SetPropertyCalls<DeploymentActionProperty>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                Expression<Func<DeploymentActionProperty, bool>> predicate,
                Expression<Func<SetPropertyCalls<DeploymentActionProperty>, SetPropertyCalls<DeploymentActionProperty>>> setters,
                CancellationToken _) =>
            {
                var matching = store.Where(predicate.Compile()).ToList();
                var call = (MethodCallExpression)setters.Body;
                var newValue = Expression.Lambda<Func<string>>(call.Arguments[1]).Compile().Invoke();
                foreach (var row in matching) row.PropertyValue = newValue;
                return matching.Count;
            });

        var target = new DeploymentActionPropertyAtRestRewrapTarget(repository.Object, v3Service);
        var result = await target.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero);

        result.RewrappedCount.ShouldBe(1);
        result.FailedCount.ShouldBe(1);
        result.RemainingCount.ShouldBe(1);
        v3Service.IsCurrentFormatAndKey(store[1].PropertyValue).ShouldBeTrue();
        v3Service.Decrypt(store[1].PropertyValue, SecretActionProperties.Context).ShouldBe("step-secret");
        store[2].PropertyValue.ShouldBe("#{MyVariable}");
        store[3].PropertyValue.ShouldBe("plain-text");
    }

    private sealed class VariableRewrapHarness
    {
        public VariableAtRestRewrapTarget Target { get; }

        public VariableRewrapHarness(
            List<Variable> store,
            IVariableEncryptionService encryptionService,
            Action beforeCompareAndSet = null,
            Action afterSetCompleted = null,
            Action onEnterLock = null,
            SecuritySetting setting = null)
        {
            var repository = new Mock<IRepository>();
            var dataProvider = new Mock<IVariableDataProvider>();

            repository.Setup(r => r.QueryNoTracking<Variable>(It.IsAny<Expression<Func<Variable, bool>>>()))
                .Returns((Expression<Func<Variable, bool>> predicate) =>
                {
                    var compiled = predicate?.Compile();
                    var filtered = compiled == null ? store.ToList() : store.Where(compiled).ToList();
                    return filtered.AsQueryable().BuildMock();
                });

            dataProvider.Setup(p => p.ExecuteWithVariableSetLockedAsync(It.IsAny<int>(), It.IsAny<Func<CancellationToken, Task<int>>>(), It.IsAny<CancellationToken>()))
                .Returns(async (int _, Func<CancellationToken, Task<int>> action, CancellationToken ct) =>
                {
                    onEnterLock?.Invoke();
                    var updated = await action(ct);
                    afterSetCompleted?.Invoke();
                    return updated;
                });

            dataProvider.Setup(p => p.GetStoredVariablesByVariableSetIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int setId, CancellationToken _) => store.Where(v => v.VariableSetId == setId).Select(VariableEncryptionService.CloneVariable).ToList());

            repository.Setup(r => r.ExecuteUpdateAsync(
                    It.IsAny<Expression<Func<Variable, bool>>>(),
                    It.IsAny<Expression<Func<SetPropertyCalls<Variable>, SetPropertyCalls<Variable>>>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((
                    Expression<Func<Variable, bool>> predicate,
                    Expression<Func<SetPropertyCalls<Variable>, SetPropertyCalls<Variable>>> setters,
                    CancellationToken _) =>
                {
                    beforeCompareAndSet?.Invoke();

                    var compiled = predicate.Compile();
                    var matching = store.Where(compiled).ToList();
                    if (matching.Count == 0) return 0;

                    var newValue = ExtractSetValue(setters);
                    foreach (var row in matching)
                        row.Value = newValue;

                    return matching.Count;
                });

            Target = new VariableAtRestRewrapTarget(repository.Object, dataProvider.Object, encryptionService, setting);
        }

        private static string ExtractSetValue(Expression<Func<SetPropertyCalls<Variable>, SetPropertyCalls<Variable>>> setters)
        {
            var call = (MethodCallExpression)setters.Body;
            var valueExpr = call.Arguments[1];
            return Expression.Lambda<Func<string>>(valueExpr).Compile().Invoke();
        }
    }

    private static SecuritySetting BuildSetting(string writeFormat, int? batchSize = null, int? delayMs = null, int? maxVariablesPerRun = null)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(VariableEncryptionServiceB10Tests.GetTestMasterKey())
        };
        if (writeFormat != null) values["Security:VariableEncryption:WriteFormat"] = writeFormat;
        if (batchSize.HasValue) values["Security:VariableEncryption:RewrapBatchSize"] = batchSize.Value.ToString();
        if (delayMs.HasValue) values["Security:VariableEncryption:RewrapBatchDelayMs"] = delayMs.Value.ToString();
        if (maxVariablesPerRun.HasValue) values["Security:VariableEncryption:RewrapMaxVariablesPerRun"] = maxVariablesPerRun.Value.ToString();

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new SecuritySetting(config);
    }

    private static VariableEncryptionService MakeService(byte[] key, string writeFormat)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key),
                ["Security:VariableEncryption:WriteFormat"] = writeFormat
            })
            .Build();
        return new VariableEncryptionService(new SecuritySetting(config));
    }

    private static VariableEncryptionService MakeKeyRingService(int activeKeyId, string writeFormat, Dictionary<int, byte[]> keys)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:ActiveKeyId"] = activeKeyId.ToString(),
            ["Security:VariableEncryption:WriteFormat"] = writeFormat
        };
        foreach (var (id, material) in keys)
            values[$"Security:VariableEncryption:Keys:{id}"] = Convert.ToBase64String(material);

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new VariableEncryptionService(new SecuritySetting(config));
    }
}
