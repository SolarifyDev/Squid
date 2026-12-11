using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using MockQueryable;
using Moq;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Rewrap;
using Squid.Core.Settings.Security;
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

    private sealed class VariableRewrapHarness
    {
        public VariableAtRestRewrapTarget Target { get; }

        public VariableRewrapHarness(
            List<Variable> store,
            IVariableEncryptionService encryptionService,
            Action beforeCompareAndSet = null,
            Action afterSetCompleted = null)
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

            Target = new VariableAtRestRewrapTarget(repository.Object, dataProvider.Object, encryptionService);
        }

        private static string ExtractSetValue(Expression<Func<SetPropertyCalls<Variable>, SetPropertyCalls<Variable>>> setters)
        {
            var call = (MethodCallExpression)setters.Body;
            var valueExpr = call.Arguments[1];
            return Expression.Lambda<Func<string>>(valueExpr).Compile().Invoke();
        }
    }

    private static SecuritySetting BuildSetting(string writeFormat, int? batchSize = null, int? delayMs = null)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(VariableEncryptionServiceB10Tests.GetTestMasterKey())
        };
        if (writeFormat != null) values["Security:VariableEncryption:WriteFormat"] = writeFormat;
        if (batchSize.HasValue) values["Security:VariableEncryption:RewrapBatchSize"] = batchSize.Value.ToString();
        if (delayMs.HasValue) values["Security:VariableEncryption:RewrapBatchDelayMs"] = delayMs.Value.ToString();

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
