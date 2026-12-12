using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Rewrap;
using Squid.Core.Settings.Security;
using Squid.Core.Setup.Secrets;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.IntegrationTests.Services.Deployments.Variable;

/// <summary>
/// Proves save-path performance and rewrap correctness on real PostgreSQL under the real variable-set lock:
/// saving 300 masked secrets + 20 changed secrets completes well within the CI time budget, preserving
/// untouched ciphertexts verbatim and encrypting changed values under V3.
/// </summary>
public class VariableSetPerformanceIntegrationTests : IntegrationTestBase<VariableSetPerformanceIntegrationTests>
{
    public VariableSetPerformanceIntegrationTests()
        : base("VariableSetPerformance", "squid_it_variable_set_perf", builder => builder.Register(c =>
        {
            var configuration = new ConfigurationBuilder()
                .AddConfiguration(c.Resolve<IConfiguration>())
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Security:VariableEncryption:WriteFormat"] = "V3",
                    ["Security:VariableEncryption:RewrapBatchDelayMs"] = "0"
                })
                .Build();
            return new SecuritySetting(configuration);
        }).AsSelf().SingleInstance())
    {
    }

    [Fact]
    public async Task UpdateVariableSet_ThreeHundredMaskedAndTwentyChangedSecrets_UnderRealLock_CompletesWithinBudget()
    {
        const int maskedCount = 300;
        const int changedCount = 20;
        const int totalCount = maskedCount + changedCount;

        var initialVariables = Enumerable.Range(0, totalCount)
            .Select(i => new VariableModel
            {
                Name = $"Secret.{i:D3}",
                Value = $"initial-secret-{i:D3}",
                Type = VariableType.Password,
                IsSensitive = true,
                SortOrder = i
            })
            .ToList();

        var created = await Run<IVariableService, VariableSetDto>(s => s.CreateVariableSetAsync(new CreateVariableSetCommand
        {
            OwnerId = 1,
            OwnerType = VariableSetOwnerType.Project,
            SpaceId = 1,
            Name = "PerfTestSet",
            Variables = initialVariables
        }, CancellationToken.None));

        var beforeByName = await Run<SquidDbContext, Dictionary<string, string>>(async db =>
            (await db.Set<Core.Persistence.Entities.Deployments.Variable>()
                .AsNoTracking()
                .Where(v => v.VariableSetId == created.Id)
                .ToListAsync())
            .ToDictionary(v => v.Name, v => v.Value));

        var updateVariables = Enumerable.Range(0, totalCount)
            .Select(i => new VariableModel
            {
                Name = $"Secret.{i:D3}",
                Value = i < maskedCount ? MaskedSensitiveValues.Mask : $"updated-secret-{i:D3}",
                Type = VariableType.Password,
                IsSensitive = true,
                SortOrder = i
            })
            .ToList();

        var stopwatch = Stopwatch.StartNew();
        await Run<IVariableService>(s => s.UpdateVariableSetAsync(new UpdateVariableSetCommand
        {
            Id = created.Id,
            OwnerId = 1,
            OwnerType = VariableSetOwnerType.Project,
            SpaceId = 1,
            Name = "PerfTestSet",
            Version = created.Version,
            Variables = updateVariables
        }, CancellationToken.None));
        stopwatch.Stop();

        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2),
            customMessage: $"300 masked + 20 changed secrets under real lock took {stopwatch.Elapsed.TotalMilliseconds:F0} ms (budget: 2000 ms).");

        var afterByName = await Run<SquidDbContext, Dictionary<string, string>>(async db =>
            (await db.Set<Core.Persistence.Entities.Deployments.Variable>()
                .AsNoTracking()
                .Where(v => v.VariableSetId == created.Id)
                .ToListAsync())
            .ToDictionary(v => v.Name, v => v.Value));

        for (var i = 0; i < maskedCount; i++)
        {
            var name = $"Secret.{i:D3}";
            afterByName[name].ShouldBe(beforeByName[name], customMessage: "untouched masked secrets must preserve stored ciphertext byte-for-byte");
        }

        var decrypted = await Run<IVariableDataProvider, List<Core.Persistence.Entities.Deployments.Variable>>(
            p => p.GetVariablesByVariableSetIdAsync(created.Id, CancellationToken.None));
        var decryptedByName = decrypted.ToDictionary(v => v.Name, v => v.Value);

        for (var i = 0; i < totalCount; i++)
        {
            var name = $"Secret.{i:D3}";
            var expected = i < maskedCount ? $"initial-secret-{i:D3}" : $"updated-secret-{i:D3}";
            decryptedByName[name].ShouldBe(expected);
        }
    }

    [Fact]
    public async Task AtRestRewrapService_UpgradesStoredV2VariablesToV3_AndSecondRunIsNoOp()
    {
        var setId = await Run<SquidDbContext, int>(async db =>
        {
            var set = new VariableSet { OwnerId = 99, OwnerType = VariableSetOwnerType.Project, SpaceId = 1, Name = "RewrapSet", Version = 1 };
            db.Set<VariableSet>().Add(set);
            await db.SaveChangesAsync();

            return set.Id;
        });

        var v2Cipher = await Run<IConfiguration, string>(cfg =>
        {
            var v2Config = new ConfigurationBuilder()
                .AddConfiguration(cfg)
                .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:WriteFormat"] = "V2" })
                .Build();
            var v2Service = new VariableEncryptionService(new SecuritySetting(v2Config));
            return Task.FromResult(v2Service.Encrypt("migrated-v2-secret", new EncryptionContext(EncryptionPurposes.Variable, setId)));
        });

        await Run<SquidDbContext>(async db =>
        {
            db.Set<Core.Persistence.Entities.Deployments.Variable>().Add(new Core.Persistence.Entities.Deployments.Variable
            {
                VariableSetId = setId,
                Name = "Legacy.V2",
                Value = v2Cipher,
                Type = VariableType.Password,
                IsSensitive = true
            });
            await db.SaveChangesAsync();
        });

        var first = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        var variableResult = first.Targets.Single(t => t.TargetName == "variable");
        variableResult.RewrappedCount.ShouldBeGreaterThanOrEqualTo(1);
        variableResult.RemainingCount.ShouldBe(0);

        var storedAfter = await Run<SquidDbContext, string>(db =>
            db.Set<Core.Persistence.Entities.Deployments.Variable>()
                .AsNoTracking()
                .Where(v => v.VariableSetId == setId && v.Name == "Legacy.V2")
                .Select(v => v.Value)
                .SingleAsync());
        storedAfter.ShouldStartWith("SQUID_ENCRYPTED_V3:");

        var decrypted = await Run<IVariableDataProvider, List<Core.Persistence.Entities.Deployments.Variable>>(
            p => p.GetVariablesByVariableSetIdAsync(setId, CancellationToken.None));
        decrypted.Single(v => v.Name == "Legacy.V2").Value.ShouldBe("migrated-v2-secret");

        var second = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        second.Targets.Single(t => t.TargetName == "variable").RewrappedCount.ShouldBe(0);
    }

    [Fact]
    public async Task PostgresAtRestRewrapLock_SerializesClusterWideAndReleasesCleanly()
    {
        var connStr = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var lock1 = new PostgresAtRestRewrapLock(connStr);
        var lock2 = new PostgresAtRestRewrapLock(connStr);

        await using (var handle1 = await lock1.TryAcquireAsync())
        {
            handle1.ShouldNotBeNull();
            (await lock2.TryAcquireAsync()).ShouldBeNull("concurrent worker must skip when advisory lock is held");
        }

        await using var handleAfterRelease = await lock2.TryAcquireAsync();
        handleAfterRelease.ShouldNotBeNull("lock must be acquirable immediately after first worker releases it");
    }

    [Fact]
    public async Task AtRestRewrapService_UpgradesServerSecretRowFromV2ToV3_AndSecondRunIsNoOp()
    {
        var connStr = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var v2ServerSecret = await Run<IConfiguration, string>(cfg =>
        {
            var v2Config = new ConfigurationBuilder()
                .AddConfiguration(cfg)
                .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:WriteFormat"] = "V2" })
                .Build();
            var v2Service = new VariableEncryptionService(new SecuritySetting(v2Config));
            return Task.FromResult(v2Service.Encrypt("jwt-signing-secret-v2", ServerSecretStore.Context));
        });

        const string secretName = "Test:Rewrap:JwtKey";
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO server_secret (name, value) VALUES ($1, $2) ON CONFLICT (name) DO UPDATE SET value = $2", conn);
            cmd.Parameters.AddWithValue(secretName);
            cmd.Parameters.AddWithValue(v2ServerSecret);
            await cmd.ExecuteNonQueryAsync();
        }

        var first = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        var serverSecretResult = first.Targets.Single(t => t.TargetName == "server_secret.value");
        serverSecretResult.RewrappedCount.ShouldBeGreaterThanOrEqualTo(1);
        serverSecretResult.RemainingCount.ShouldBe(0);

        string storedAfter;
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT value FROM server_secret WHERE name = $1", conn);
            cmd.Parameters.AddWithValue(secretName);
            storedAfter = (string)await cmd.ExecuteScalarAsync();
        }

        storedAfter.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        var opened = await Run<IVariableEncryptionService, string>(e => Task.FromResult(e.Decrypt(storedAfter, ServerSecretStore.Context)));
        opened.ShouldBe("jwt-signing-secret-v2");

        var second = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        second.Targets.Single(t => t.TargetName == "server_secret.value").RewrappedCount.ShouldBe(0);
    }

    [Fact]
    public async Task AtRestRewrapService_UpgradesMachineEndpointJsonbSecretsFromV2ToV3_AndSecondRunIsNoOp()
    {
        var v2ProxyPw = await Run<IConfiguration, string>(cfg =>
        {
            var v2Config = new ConfigurationBuilder()
                .AddConfiguration(cfg)
                .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:WriteFormat"] = "V2" })
                .Build();
            var v2Service = new VariableEncryptionService(new SecuritySetting(v2Config));
            return Task.FromResult(v2Service.Encrypt("pg-ssh-proxy-pw", EndpointSecretFields.Context));
        });

        var endpointJson = JsonSerializer.Serialize(new SshEndpointDto
        {
            CommunicationStyle = nameof(CommunicationStyle.Ssh),
            Host = "ssh-it.internal",
            Port = 22,
            ProxyPassword = v2ProxyPw
        });

        var machineId = await Run<SquidDbContext, int>(async db =>
        {
            var name = $"rewrap-ssh-{Guid.NewGuid():N}";
            var pollingName = $"rewrap-poll-{Guid.NewGuid():N}";
            var machine = new Machine
            {
                Name = name,
                Slug = name,
                SpaceId = 1,
                Endpoint = endpointJson,
                Roles = "[]",
                EnvironmentIds = "[]",
                HealthStatus = MachineHealthStatus.Unknown
            };
            var pollingMachine = new Machine
            {
                Name = pollingName,
                Slug = pollingName,
                SpaceId = 1,
                Endpoint = JsonSerializer.Serialize(new TentaclePollingEndpointDto
                {
                    CommunicationStyle = nameof(CommunicationStyle.TentaclePolling),
                    SubscriptionId = "poll://test",
                    Thumbprint = "ABCDEF"
                }),
                Roles = "[]",
                EnvironmentIds = "[]",
                HealthStatus = MachineHealthStatus.Unknown
            };
            db.Set<Machine>().AddRange(machine, pollingMachine);
            await db.SaveChangesAsync();
            return machine.Id;
        });

        var first = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        var machineResult = first.Targets.Single(t => t.TargetName == "machine.endpoint");
        machineResult.RewrappedCount.ShouldBeGreaterThanOrEqualTo(1);
        machineResult.RemainingCount.ShouldBe(0);

        var storedAfter = await Run<SquidDbContext, string>(db =>
            db.Set<Machine>().AsNoTracking().Where(m => m.Id == machineId).Select(m => m.Endpoint).SingleAsync());
        var dto = JsonSerializer.Deserialize<SshEndpointDto>(storedAfter);
        dto.Host.ShouldBe("ssh-it.internal");
        dto.ProxyPassword.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        var opened = await Run<IVariableEncryptionService, string>(e => Task.FromResult(e.Decrypt(dto.ProxyPassword, EndpointSecretFields.Context)));
        opened.ShouldBe("pg-ssh-proxy-pw");

        var second = await Run<IAtRestRewrapService, AtRestRewrapSummary>(s => s.ExecuteAsync());
        second.Targets.Single(t => t.TargetName == "machine.endpoint").RewrappedCount.ShouldBe(0);
    }

    [Fact]
    public async Task PublishedSecretReplacer_WithInvalidWriteFormat_FailsFastWithoutOverwritingExistingServerSecret()
    {
        var connStr = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var masterKey = await Run<IConfiguration, string>(cfg => Task.FromResult(cfg["Security:VariableEncryption:MasterKey"]));
        var validProtector = ServerSecretProtection.TryCreate(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:MasterKey"] = masterKey })
            .Build());
        var existingSealed = validProtector.Protect("existing-prod-jwt-signing-key", ServerSecretStore.Context);

        const string jwtPath = "Authentication:Jwt:SymmetricKey";
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO server_secret (name, value) VALUES ($1, $2) ON CONFLICT (name) DO UPDATE SET value = $2", conn);
            cmd.Parameters.AddWithValue(jwtPath);
            cmd.Parameters.AddWithValue(existingSealed);
            await cmd.ExecuteNonQueryAsync();
        }

        var typoConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = masterKey,
                ["Security:VariableEncryption:WriteFormat"] = "V4",
                [jwtPath] = ""
            })
            .Build();

        Should.Throw<InvalidOperationException>(() => PublishedSecretReplacer.Resolve(typoConfig, connStr, isDevelopment: false));

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT value FROM server_secret WHERE name = $1", conn);
            cmd.Parameters.AddWithValue(jwtPath);
            var storedAfter = (string)await cmd.ExecuteScalarAsync();
            storedAfter.ShouldBe(existingSealed, customMessage: "a static config typo must abort before touching server_secret");
        }
    }

    [Fact]
    public async Task DeploymentActionPropertyRewrap_KeysetPaginationAcrossPages_ExecutesCleanlyOnPostgreSql()
    {
        var v2Secret = await Run<IConfiguration, string>(cfg =>
        {
            var v2Config = new ConfigurationBuilder()
                .AddConfiguration(cfg)
                .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:WriteFormat"] = "V2" })
                .Build();
            var v2Service = new VariableEncryptionService(new SecuritySetting(v2Config));
            return Task.FromResult(v2Service.Encrypt("pg-action-secret", SecretActionProperties.Context));
        });

        var secretKeys = SecretActionProperties.Keys.Take(2).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var keyA = secretKeys[0];
        var keyB = secretKeys.Count > 1 ? secretKeys[1] : secretKeys[0];

        var actionId = await Run<SquidDbContext, int>(async db =>
        {
            var process = new DeploymentProcess { ProjectId = 1, SpaceId = 1, Version = 1 };
            db.Set<DeploymentProcess>().Add(process);
            await db.SaveChangesAsync();

            var step = new DeploymentStep { ProcessId = process.Id, Name = "Step1", StepOrder = 1, StepType = "Action", Condition = "Success", StartTrigger = "" };
            db.Set<DeploymentStep>().Add(step);
            await db.SaveChangesAsync();

            var action = new DeploymentAction { StepId = step.Id, Name = "Act1", ActionOrder = 1, ActionType = "Squid.Script" };
            db.Set<DeploymentAction>().Add(action);
            await db.SaveChangesAsync();

            // Add a non-secret row sorting first so page 1 (pageSize=1) skips it and forces page 2 to execute
            // the composite (ActionId, PropertyName) keyset cursor SQL predicate against PostgreSQL.
            db.Set<DeploymentActionProperty>().Add(new DeploymentActionProperty { ActionId = action.Id, PropertyName = "000.NonSecret", PropertyValue = v2Secret });
            db.Set<DeploymentActionProperty>().Add(new DeploymentActionProperty { ActionId = action.Id, PropertyName = keyA, PropertyValue = v2Secret });
            if (keyB != keyA)
                db.Set<DeploymentActionProperty>().Add(new DeploymentActionProperty { ActionId = action.Id, PropertyName = keyB, PropertyValue = v2Secret });
            await db.SaveChangesAsync();

            return action.Id;
        });

        // maxBatches=1 -> pageSize=1: page 1 skips 000.NonSecret, page 2 exercises keyset (ActionId, PropertyName) on PostgreSQL.
        var first = await Run<DeploymentActionPropertyAtRestRewrapTarget, AtRestRewrapTargetResult>(
            t => t.RewrapAsync(maxBatches: 1, batchDelay: TimeSpan.Zero));
        first.RewrappedCount.ShouldBe(1);

        var second = await Run<DeploymentActionPropertyAtRestRewrapTarget, AtRestRewrapTargetResult>(
            t => t.RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero));
        second.RewrappedCount.ShouldBe(keyB != keyA ? 1 : 0);

        var storedProps = await Run<SquidDbContext, List<DeploymentActionProperty>>(db =>
            db.Set<DeploymentActionProperty>().AsNoTracking().Where(p => p.ActionId == actionId).ToListAsync());
        storedProps.Single(p => p.PropertyName == "000.NonSecret").PropertyValue.ShouldBe(v2Secret);
        storedProps.Where(p => p.PropertyName != "000.NonSecret").ShouldAllBe(p => p.PropertyValue.StartsWith("SQUID_ENCRYPTED_V3:", StringComparison.Ordinal));
    }
}
