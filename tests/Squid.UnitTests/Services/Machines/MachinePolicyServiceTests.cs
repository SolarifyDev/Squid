using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Machines;

namespace Squid.UnitTests.Services.Machines;

public class MachinePolicyServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    // ========================================================================
    // RPC Retry Policy — round-trip
    // ========================================================================

    [Fact]
    public void ToDto_DeserializesRpcCallRetryPolicy()
    {
        var rpcPolicy = new MachineRpcCallRetryPolicyDto
        {
            Enabled = false,
            DeploymentRetryDurationSeconds = 300,
            HealthCheckRetryDurationSeconds = 120
        };

        var entity = new MachinePolicy
        {
            Id = 1, SpaceId = 1, Name = "test",
            MachineRpcCallRetryPolicy = JsonSerializer.Serialize(rpcPolicy, JsonOptions)
        };

        var dto = MachinePolicyService.ToDto(entity);

        dto.MachineRpcCallRetryPolicy.Enabled.ShouldBeFalse();
        dto.MachineRpcCallRetryPolicy.DeploymentRetryDurationSeconds.ShouldBe(300);
        dto.MachineRpcCallRetryPolicy.HealthCheckRetryDurationSeconds.ShouldBe(120);
    }

    [Fact]
    public void ApplyDto_SerializesRpcCallRetryPolicy()
    {
        var dto = new MachinePolicyDto
        {
            SpaceId = 1, Name = "test",
            MachineRpcCallRetryPolicy = new MachineRpcCallRetryPolicyDto
            {
                Enabled = true,
                DeploymentRetryDurationSeconds = 200,
                HealthCheckRetryDurationSeconds = 100
            }
        };

        var entity = new MachinePolicy();
        MachinePolicyService.ApplyDto(entity, dto);

        entity.MachineRpcCallRetryPolicy.ShouldNotBeNullOrWhiteSpace();

        var deserialized = JsonSerializer.Deserialize<MachineRpcCallRetryPolicyDto>(entity.MachineRpcCallRetryPolicy, JsonOptions);

        deserialized.Enabled.ShouldBeTrue();
        deserialized.DeploymentRetryDurationSeconds.ShouldBe(200);
        deserialized.HealthCheckRetryDurationSeconds.ShouldBe(100);
    }

    // ========================================================================
    // ScriptPolicy key migration
    // ========================================================================

    [Theory]
    [InlineData("KubernetesApi", "Bash")]
    [InlineData("KubernetesAgent", "Bash")]
    [InlineData("Ssh", "Bash")]
    [InlineData("WindowsTentacle", "PowerShell")]
    public void MigrateScriptPolicyKeys_CommunicationStyleToScriptSyntax(string oldKey, string expectedKey)
    {
        var dto = new MachineHealthCheckPolicyDto
        {
            ScriptPolicies = new Dictionary<string, MachineScriptPolicyDto>
            {
                [oldKey] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "echo test" }
            }
        };

        var migrated = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        migrated.ScriptPolicies.ShouldContainKey(expectedKey);
        migrated.ScriptPolicies.ShouldNotContainKey(oldKey);
    }

    [Fact]
    public void MigrateScriptPolicyKeys_AlreadyScriptSyntax_PreservesKeys()
    {
        var dto = new MachineHealthCheckPolicyDto
        {
            ScriptPolicies = new Dictionary<string, MachineScriptPolicyDto>
            {
                ["Bash"] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "echo test" }
            }
        };

        var migrated = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        migrated.ScriptPolicies.ShouldContainKey("Bash");
        migrated.ScriptPolicies.Count.ShouldBe(1);
    }

    [Fact]
    public void MigrateScriptPolicyKeys_MultipleOldKeys_DeduplicatesByTryAdd()
    {
        var dto = new MachineHealthCheckPolicyDto
        {
            ScriptPolicies = new Dictionary<string, MachineScriptPolicyDto>
            {
                ["KubernetesApi"] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "k8s-api script" },
                ["KubernetesAgent"] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "k8s-agent script" }
            }
        };

        var migrated = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        migrated.ScriptPolicies.Count.ShouldBe(1);
        migrated.ScriptPolicies.ShouldContainKey("Bash");
    }

    [Fact]
    public void MigrateScriptPolicyKeys_NullScriptPolicies_ReturnsDto()
    {
        var dto = new MachineHealthCheckPolicyDto { ScriptPolicies = null };

        var result = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        result.ShouldBe(dto);
        result.ScriptPolicies.ShouldBeNull();
    }

    [Fact]
    public void MigrateScriptPolicyKeys_EmptyScriptPolicies_ReturnsUnchanged()
    {
        var dto = new MachineHealthCheckPolicyDto { ScriptPolicies = new() };

        var result = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        result.ScriptPolicies.ShouldBeEmpty();
    }

    [Fact]
    public void MigrateScriptPolicyKeys_MixedOldAndNewKeys_NewKeyTakesPriority()
    {
        var dto = new MachineHealthCheckPolicyDto
        {
            ScriptPolicies = new Dictionary<string, MachineScriptPolicyDto>
            {
                ["KubernetesApi"] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "old script" },
                ["Bash"] = new() { RunType = ScriptPolicyRunType.CustomScript, ScriptBody = "new script" }
            }
        };

        var migrated = MachinePolicyService.MigrateScriptPolicyKeys(dto);

        migrated.ScriptPolicies.Count.ShouldBe(1);
        migrated.ScriptPolicies["Bash"].ScriptBody.ShouldBe("new script");
    }

    [Fact]
    public void MigrateScriptPolicyKeys_NullDto_ReturnsNull()
    {
        MachinePolicyService.MigrateScriptPolicyKeys(null).ShouldBeNull();
    }

    // ========================================================================
    // Connectivity Policy — full round-trip
    // ========================================================================

    [Fact]
    public void ToDto_ConnectivityPolicy_AllFields_RoundTrip()
    {
        var connectivityDto = new MachineConnectivityPolicyDto
        {
            MachineConnectivityBehavior = MachineConnectivityBehavior.MayBeOfflineAndCanBeSkipped,
            ConnectTimeoutSeconds = 30,
            RetryAttempts = 3,
            RetryWaitIntervalSeconds = 2,
            RetryTimeLimitSeconds = 120,
            PollingRequestQueueTimeoutSeconds = 300
        };

        var entity = new MachinePolicy
        {
            Id = 1, SpaceId = 1, Name = "test",
            MachineConnectivityPolicy = JsonSerializer.Serialize(connectivityDto, JsonOptions)
        };

        var dto = MachinePolicyService.ToDto(entity);

        dto.MachineConnectivityPolicy.MachineConnectivityBehavior.ShouldBe(MachineConnectivityBehavior.MayBeOfflineAndCanBeSkipped);
        dto.MachineConnectivityPolicy.ConnectTimeoutSeconds.ShouldBe(30);
        dto.MachineConnectivityPolicy.RetryAttempts.ShouldBe(3);
        dto.MachineConnectivityPolicy.PollingRequestQueueTimeoutSeconds.ShouldBe(300);
    }

    // ========================================================================
    // Update Policy — K8s agent behavior
    // ========================================================================

    [Fact]
    public void ToDto_UpdatePolicy_KubernetesAgentBehavior()
    {
        var updateDto = new MachineUpdatePolicyDto
        {
            CalamariUpdateBehavior = CalamariUpdateBehavior.UpdateAlways,
            TentacleUpdateBehavior = AgentUpdateBehavior.Update,
            KubernetesAgentUpdateBehavior = AgentUpdateBehavior.Update,
            TentacleUpdateAccountId = 42
        };

        var entity = new MachinePolicy
        {
            Id = 1, SpaceId = 1, Name = "test",
            MachineUpdatePolicy = JsonSerializer.Serialize(updateDto, JsonOptions)
        };

        var dto = MachinePolicyService.ToDto(entity);

        dto.MachineUpdatePolicy.CalamariUpdateBehavior.ShouldBe(CalamariUpdateBehavior.UpdateAlways);
        dto.MachineUpdatePolicy.TentacleUpdateBehavior.ShouldBe(AgentUpdateBehavior.Update);
        dto.MachineUpdatePolicy.KubernetesAgentUpdateBehavior.ShouldBe(AgentUpdateBehavior.Update);
        dto.MachineUpdatePolicy.TentacleUpdateAccountId.ShouldBe(42);
    }

    // ========================================================================
    // JSON enum serialization
    // ========================================================================

    [Fact]
    public void Serialize_Deserialize_EnumsAsStrings()
    {
        var dto = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Cron,
            HealthCheckType = PolicyHealthCheckType.OnlyConnectivity,
            ScriptPolicies = new Dictionary<string, MachineScriptPolicyDto>
            {
                ["Bash"] = new() { RunType = ScriptPolicyRunType.CustomScript }
            }
        };

        var json = MachinePolicyService.Serialize(dto);

        json.ShouldContain("\"Cron\"");
        json.ShouldContain("\"OnlyConnectivity\"");
        json.ShouldContain("\"CustomScript\"");
        json.ShouldNotContain("\"2\""); // enum int value for Cron
        json.ShouldNotContain("\"1\""); // enum int value for OnlyConnectivity

        var roundTripped = MachinePolicyService.Deserialize<MachineHealthCheckPolicyDto>(json);

        roundTripped.HealthCheckScheduleType.ShouldBe(HealthCheckScheduleType.Cron);
        roundTripped.HealthCheckType.ShouldBe(PolicyHealthCheckType.OnlyConnectivity);
        roundTripped.ScriptPolicies["Bash"].RunType.ShouldBe(ScriptPolicyRunType.CustomScript);
    }

    // ========================================================================
    // JSON backward compatibility — old DB format
    // ========================================================================

    [Fact]
    public void Deserialize_OldJsonWithStringEnums_RoundTripsCorrectly()
    {
        var oldJson = """
        {
            "healthCheckScheduleType": "Interval",
            "healthCheckIntervalSeconds": 1800,
            "healthCheckType": "RunScript",
            "scriptPolicies": {
                "Bash": { "runType": "CustomScript", "scriptBody": "echo test" }
            }
        }
        """;

        var deserialized = MachinePolicyService.Deserialize<MachineHealthCheckPolicyDto>(oldJson);

        deserialized.HealthCheckScheduleType.ShouldBe(HealthCheckScheduleType.Interval);
        deserialized.HealthCheckType.ShouldBe(PolicyHealthCheckType.RunScript);
        deserialized.HealthCheckIntervalSeconds.ShouldBe(1800);
        deserialized.ScriptPolicies["Bash"].RunType.ShouldBe(ScriptPolicyRunType.CustomScript);
        deserialized.ScriptPolicies["Bash"].ScriptBody.ShouldBe("echo test");
    }

    [Fact]
    public void Deserialize_OldJsonWithoutNewFields_DefaultsCorrectly()
    {
        // Simulates old DB record that only had intervalSeconds and scriptPolicies
        var oldJson = """
        {
            "healthCheckIntervalSeconds": 600,
            "scriptPolicies": {}
        }
        """;

        var deserialized = MachinePolicyService.Deserialize<MachineHealthCheckPolicyDto>(oldJson);

        deserialized.HealthCheckScheduleType.ShouldBe(HealthCheckScheduleType.Interval);
        deserialized.HealthCheckType.ShouldBe(PolicyHealthCheckType.RunScript);
        deserialized.HealthCheckIntervalSeconds.ShouldBe(600);
        deserialized.HealthCheckCronExpression.ShouldBeNull();
    }

    // ========================================================================
    // DTO default values
    // ========================================================================

    [Fact]
    public void MachineHealthCheckPolicyDto_DefaultValues()
    {
        var dto = new MachineHealthCheckPolicyDto();

        dto.HealthCheckScheduleType.ShouldBe(HealthCheckScheduleType.Interval);
        dto.HealthCheckIntervalSeconds.ShouldBe(3600);
        dto.HealthCheckType.ShouldBe(PolicyHealthCheckType.RunScript);
        dto.HealthCheckCronExpression.ShouldBeNull();
        dto.ScriptPolicies.ShouldNotBeNull();
        dto.ScriptPolicies.ShouldBeEmpty();
    }

    [Fact]
    public void MachineConnectivityPolicyDto_DefaultValues()
    {
        var dto = new MachineConnectivityPolicyDto();

        dto.MachineConnectivityBehavior.ShouldBe(MachineConnectivityBehavior.ExpectedToBeOnline);
        dto.ConnectTimeoutSeconds.ShouldBe(60);
        dto.RetryAttempts.ShouldBe(5);
        dto.RetryWaitIntervalSeconds.ShouldBe(1);
        dto.RetryTimeLimitSeconds.ShouldBe(300);
        dto.PollingRequestQueueTimeoutSeconds.ShouldBe(600);
    }

    [Fact]
    public void MachineRpcCallRetryPolicyDto_DefaultValues()
    {
        var dto = new MachineRpcCallRetryPolicyDto();

        dto.Enabled.ShouldBeTrue();
        dto.DeploymentRetryDurationSeconds.ShouldBe(150);
        dto.HealthCheckRetryDurationSeconds.ShouldBe(150);
    }

    // ========================================================================
    // ApplyDto — full field round-trip
    // ========================================================================

    [Fact]
    public void ApplyDto_AllPolicies_SerializedCorrectly()
    {
        var dto = new MachinePolicyDto
        {
            SpaceId = 1, Name = "full-test",
            MachineHealthCheckPolicy = new MachineHealthCheckPolicyDto { HealthCheckIntervalSeconds = 600 },
            MachineConnectivityPolicy = new MachineConnectivityPolicyDto { ConnectTimeoutSeconds = 45 },
            MachineCleanupPolicy = new MachineCleanupPolicyDto { DeleteMachinesBehavior = DeleteMachinesBehavior.DeleteUnavailableMachines },
            MachineUpdatePolicy = new MachineUpdatePolicyDto { CalamariUpdateBehavior = CalamariUpdateBehavior.UpdateAlways },
            MachineRpcCallRetryPolicy = new MachineRpcCallRetryPolicyDto { Enabled = false }
        };

        var entity = new MachinePolicy();
        MachinePolicyService.ApplyDto(entity, dto);

        entity.MachineHealthCheckPolicy.ShouldNotBeNullOrWhiteSpace();
        entity.MachineConnectivityPolicy.ShouldNotBeNullOrWhiteSpace();
        entity.MachineCleanupPolicy.ShouldNotBeNullOrWhiteSpace();
        entity.MachineUpdatePolicy.ShouldNotBeNullOrWhiteSpace();
        entity.MachineRpcCallRetryPolicy.ShouldNotBeNullOrWhiteSpace();

        // Round-trip verification
        var roundTripped = MachinePolicyService.ToDto(entity);

        roundTripped.MachineHealthCheckPolicy.HealthCheckIntervalSeconds.ShouldBe(600);
        roundTripped.MachineConnectivityPolicy.ConnectTimeoutSeconds.ShouldBe(45);
        roundTripped.MachineCleanupPolicy.DeleteMachinesBehavior.ShouldBe(DeleteMachinesBehavior.DeleteUnavailableMachines);
        roundTripped.MachineUpdatePolicy.CalamariUpdateBehavior.ShouldBe(CalamariUpdateBehavior.UpdateAlways);
        roundTripped.MachineRpcCallRetryPolicy.Enabled.ShouldBeFalse();
    }

    // ========================================================================
    // DefaultMachinePolicyProvisioner — BuildDefaultPolicy
    // ========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void BuildDefaultPolicy_IsTheDefaultOfTheGivenSpace(int spaceId)
    {
        var policy = DefaultMachinePolicyProvisioner.BuildDefaultPolicy(spaceId);

        policy.IsDefault.ShouldBeTrue();
        policy.Name.ShouldBe("Default Machine Policy");
        policy.SpaceId.ShouldBe(spaceId);
    }

    [Fact]
    public void BuildDefaultPolicy_AllJsonFieldsPopulated()
    {
        var policy = DefaultMachinePolicyProvisioner.BuildDefaultPolicy(1);

        policy.MachineHealthCheckPolicy.ShouldNotBeNullOrWhiteSpace();
        policy.MachineConnectivityPolicy.ShouldNotBeNullOrWhiteSpace();
        policy.MachineCleanupPolicy.ShouldNotBeNullOrWhiteSpace();
        policy.MachineUpdatePolicy.ShouldNotBeNullOrWhiteSpace();
        policy.MachineRpcCallRetryPolicy.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void BuildDefaultPolicy_RoundTripsToDefaultDtoValues()
    {
        var policy = DefaultMachinePolicyProvisioner.BuildDefaultPolicy(1);
        var dto = MachinePolicyService.ToDto(policy);

        dto.MachineHealthCheckPolicy.HealthCheckScheduleType.ShouldBe(HealthCheckScheduleType.Interval);
        dto.MachineHealthCheckPolicy.HealthCheckIntervalSeconds.ShouldBe(3600);
        dto.MachineConnectivityPolicy.MachineConnectivityBehavior.ShouldBe(MachineConnectivityBehavior.ExpectedToBeOnline);
        dto.MachineCleanupPolicy.DeleteMachinesBehavior.ShouldBe(DeleteMachinesBehavior.DoNotDelete);
        dto.MachineUpdatePolicy.CalamariUpdateBehavior.ShouldBe(CalamariUpdateBehavior.UpdateOnDeployment);
        dto.MachineRpcCallRetryPolicy.Enabled.ShouldBeTrue();
    }

    // ========================================================================
    // DeleteAsync — reassign machines to default policy
    // ========================================================================

    [Fact]
    public async Task DeletePolicy_ReassignsMachinesToDefaultPolicy()
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();
        var machineDataProvider = new Mock<IMachineDataProvider>();

        var customPolicy = new MachinePolicy { Id = 2, Name = "Custom", IsDefault = false };
        var defaultPolicy = new MachinePolicy { Id = 1, Name = "Default", IsDefault = true };

        var machines = new List<Machine>
        {
            new() { Id = 10, Name = "m1", MachinePolicyId = 2 },
            new() { Id = 11, Name = "m2", MachinePolicyId = 2 }
        };

        policyDataProvider.Setup(p => p.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(customPolicy);
        policyDataProvider.Setup(p => p.GetDefaultAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(defaultPolicy);
        machineDataProvider.Setup(p => p.GetMachinesByPolicyIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(machines);

        var service = new MachinePolicyService(policyDataProvider.Object, machineDataProvider.Object);

        await service.DeleteAsync(new DeleteMachinePolicyCommand { Id = 2 });

        machines[0].MachinePolicyId.ShouldBe(1);
        machines[1].MachinePolicyId.ShouldBe(1);
        machineDataProvider.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        policyDataProvider.Verify(p => p.DeleteAsync(customPolicy, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeletePolicy_NoAffectedMachines_StillDeletes()
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();
        var machineDataProvider = new Mock<IMachineDataProvider>();

        var customPolicy = new MachinePolicy { Id = 2, Name = "Custom", IsDefault = false };

        policyDataProvider.Setup(p => p.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(customPolicy);
        machineDataProvider.Setup(p => p.GetMachinesByPolicyIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Machine>());

        var service = new MachinePolicyService(policyDataProvider.Object, machineDataProvider.Object);

        await service.DeleteAsync(new DeleteMachinePolicyCommand { Id = 2 });

        policyDataProvider.Verify(p => p.DeleteAsync(customPolicy, It.IsAny<CancellationToken>()), Times.Once);
        machineDataProvider.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeletePolicy_DefaultPolicy_Throws()
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();
        var machineDataProvider = new Mock<IMachineDataProvider>();

        var defaultPolicy = new MachinePolicy { Id = 1, Name = "Default", IsDefault = true };

        policyDataProvider.Setup(p => p.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(defaultPolicy);

        var service = new MachinePolicyService(policyDataProvider.Object, machineDataProvider.Object);

        await Should.ThrowAsync<InvalidOperationException>(() => service.DeleteAsync(new DeleteMachinePolicyCommand { Id = 1 }));

        policyDataProvider.Verify(p => p.DeleteAsync(It.IsAny<MachinePolicy>(), It.IsAny<CancellationToken>()), Times.Never);
        machineDataProvider.Verify(p => p.GetMachinesByPolicyIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========================================================================
    // Create / Update / Save — the canonical writes and the legacy save share one path
    // ========================================================================

    [Fact]
    public async Task Create_IgnoresAnIdInTheBody_AndAlwaysAddsANewPolicy()
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();
        var service = new MachinePolicyService(policyDataProvider.Object, new Mock<IMachineDataProvider>().Object);

        await service.CreateAsync(new CreateMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { Id = 7, SpaceId = 1, Name = "created" } });

        policyDataProvider.Verify(p => p.AddAsync(It.Is<MachinePolicy>(m => m.Name == "created" && m.Id == 0), It.IsAny<CancellationToken>()), Times.Once);
        policyDataProvider.Verify(p => p.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_EditsThePolicyTheCommandNames_NotTheIdInTheBody()
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();
        var named = new MachinePolicy { Id = 3, SpaceId = 1, Name = "before" };

        policyDataProvider.Setup(p => p.GetByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(named);

        var service = new MachinePolicyService(policyDataProvider.Object, new Mock<IMachineDataProvider>().Object);

        var response = await service.UpdateAsync(new UpdateMachinePolicyCommand { Id = 3, MachinePolicy = new MachinePolicyDto { Id = 9, SpaceId = 1, Name = "after" } });

        response.Data.Id.ShouldBe(3);
        response.Data.Name.ShouldBe("after");
        policyDataProvider.Verify(p => p.UpdateAsync(named, It.IsAny<CancellationToken>()), Times.Once);
        policyDataProvider.Verify(p => p.GetByIdAsync(9, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(4, false)]
    public async Task Save_AddsWithoutAnId_UpdatesWithOne(int id, bool expectAdd)
    {
        var policyDataProvider = new Mock<IMachinePolicyDataProvider>();

        policyDataProvider.Setup(p => p.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 4, SpaceId = 1 });

        var service = new MachinePolicyService(policyDataProvider.Object, new Mock<IMachineDataProvider>().Object);

        await service.SaveAsync(new SaveMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { Id = id, SpaceId = 1, Name = "saved" } });

        policyDataProvider.Verify(p => p.AddAsync(It.IsAny<MachinePolicy>(), It.IsAny<CancellationToken>()), expectAdd ? Times.Once() : Times.Never());
        policyDataProvider.Verify(p => p.UpdateAsync(It.IsAny<MachinePolicy>(), It.IsAny<CancellationToken>()), expectAdd ? Times.Never() : Times.Once());
    }

    public static TheoryData<string> MissingPolicyOperations => new() { "get", "save", "update", "delete" };

    [Theory]
    [MemberData(nameof(MissingPolicyOperations))]
    public async Task MissingPolicy_IsReportedAsNotFound_WithTheMessageLegacyRoutesAlwaysAnswered(string operation)
    {
        var service = new MachinePolicyService(new Mock<IMachinePolicyDataProvider>().Object, new Mock<IMachineDataProvider>().Object);
        var dto = new MachinePolicyDto { Id = 987654, SpaceId = 1, Name = "missing" };

        Task act() => operation switch
        {
            "get" => service.GetByIdAsync(new GetMachinePolicyRequest { Id = 987654 }),
            "save" => service.SaveAsync(new SaveMachinePolicyCommand { MachinePolicy = dto }),
            "update" => service.UpdateAsync(new UpdateMachinePolicyCommand { Id = 987654, MachinePolicy = dto }),
            _ => service.DeleteAsync(new DeleteMachinePolicyCommand { Id = 987654 })
        };

        var exception = await Should.ThrowAsync<MachinePolicyNotFoundException>(act);

        exception.Message.ShouldBe("MachinePolicy 987654 not found");
        exception.ShouldBeAssignableTo<InvalidOperationException>();
        exception.ShouldBeAssignableTo<IResourceNotFoundException>();
    }

    // ========================================================================
    // Space — a policy belongs to one space
    // ========================================================================

    public static TheoryData<string> SpaceBoundOperations => new() { "get", "save", "update", "delete" };

    [Theory]
    [MemberData(nameof(SpaceBoundOperations))]
    public async Task PolicyOfAnotherSpace_ReadsExactlyLikeAMissingOne(string operation)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();

        policies.Setup(p => p.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 5, SpaceId = 2, Name = "of space 2" });

        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        var exception = await Should.ThrowAsync<MachinePolicyNotFoundException>(() => InSpaceOne(service, operation, 5));

        exception.Message.ShouldBe("MachinePolicy 5 not found");
        policies.Verify(p => p.UpdateAsync(It.IsAny<MachinePolicy>(), It.IsAny<CancellationToken>()), Times.Never);
        policies.Verify(p => p.DeleteAsync(It.IsAny<MachinePolicy>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(SpaceBoundOperations))]
    public async Task PolicyOfTheNamedSpace_IsReached(string operation)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();

        policies.Setup(p => p.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 5, SpaceId = 1, Name = "of space 1" });
        var machines = new Mock<IMachineDataProvider>();

        machines.Setup(p => p.GetMachinesByPolicyIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var service = new MachinePolicyService(policies.Object, machines.Object);

        await Should.NotThrowAsync(() => InSpaceOne(service, operation, 5));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task NamingNoSpace_ReachesAPolicyOfAnySpace(int? spaceId)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();

        policies.Setup(p => p.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 5, SpaceId = 2, Name = "of space 2" });

        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        var response = await service.GetByIdAsync(new GetMachinePolicyRequest { SpaceId = spaceId, Id = 5 });

        response.Data.SpaceId.ShouldBe(2);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Update_KeepsTheStoredSpaceAndDefaultFlag_WhateverTheBodySays(bool storedDefault, bool bodyDefault)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();
        var stored = new MachinePolicy { Id = 5, SpaceId = 1, IsDefault = storedDefault, Name = "before" };

        policies.Setup(p => p.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        var response = await service.SaveAsync(new SaveMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { Id = 5, SpaceId = 1, IsDefault = bodyDefault, Name = "after" } });

        response.Data.SpaceId.ShouldBe(1);
        response.Data.IsDefault.ShouldBe(storedDefault);
        response.Data.Name.ShouldBe("after");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    public async Task Create_AddsToTheBodysSpace_AndIsNeverTheDefault(int spaceId, bool bodyDefault)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();
        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        await service.CreateAsync(new CreateMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { SpaceId = spaceId, IsDefault = bodyDefault, Name = "created" } });

        policies.Verify(p => p.AddAsync(It.Is<MachinePolicy>(m => m.SpaceId == spaceId && !m.IsDefault), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(null, false)]
    [InlineData(0, false)]
    public async Task LegacyList_ListsTheNamedSpacesPolicies_EverySpacesWhenItNamesNone(int? spaceId, bool bySpace)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();

        policies.Setup(p => p.GetBySpaceAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([new MachinePolicy { Id = 7, SpaceId = 2 }]);
        policies.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new MachinePolicy { Id = 7, SpaceId = 2 }, new MachinePolicy { Id = 8, SpaceId = 1 }]);

        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        var response = await service.GetAllAsync(new GetMachinePoliciesRequest { SpaceId = spaceId });

        response.Data.MachinePolicies.Select(p => p.Id).ShouldBe(bySpace ? [7] : [7, 8]);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(null, null)]
    [InlineData(0, null)]
    public async Task CanonicalList_PagesTheNamedSpacesPolicies(int? spaceId, int? expectedSpace)
    {
        var policies = new Mock<IMachinePolicyDataProvider>();

        policies.Setup(p => p.GetPageAsync(It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Message.Response.PagedResult<MachinePolicy> { Items = [] });

        var service = new MachinePolicyService(policies.Object, new Mock<IMachineDataProvider>().Object);

        await service.ListAsync(new ListMachinePoliciesRequest { SpaceId = spaceId, Skip = 0, Take = 50 });

        policies.Verify(p => p.GetPageAsync(expectedSpace, 0, 50, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_ReassignsMachinesToTheDefaultOfThePolicysOwnSpace()
    {
        var policies = new Mock<IMachinePolicyDataProvider>();
        var machines = new Mock<IMachineDataProvider>();
        var machine = new Machine { Id = 10, SpaceId = 2, MachinePolicyId = 5 };

        policies.Setup(p => p.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 5, SpaceId = 2 });
        policies.Setup(p => p.GetDefaultAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(new MachinePolicy { Id = 20, SpaceId = 2, IsDefault = true });
        machines.Setup(p => p.GetMachinesByPolicyIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync([machine]);

        await new MachinePolicyService(policies.Object, machines.Object).DeleteAsync(new DeleteMachinePolicyCommand { SpaceId = 2, Id = 5 });

        machine.MachinePolicyId.ShouldBe(20);
        policies.Verify(p => p.GetDefaultAsync(It.Is<int>(id => id != 2), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Task InSpaceOne(MachinePolicyService service, string operation, int id) => operation switch
    {
        "get" => service.GetByIdAsync(new GetMachinePolicyRequest { SpaceId = 1, Id = id }),
        "save" => service.SaveAsync(new SaveMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { Id = id, SpaceId = 1, Name = "edited" } }),
        "update" => service.UpdateAsync(new UpdateMachinePolicyCommand { Id = id, MachinePolicy = new MachinePolicyDto { SpaceId = 1, Name = "edited" } }),
        _ => service.DeleteAsync(new DeleteMachinePolicyCommand { SpaceId = 1, Id = id })
    };
}
