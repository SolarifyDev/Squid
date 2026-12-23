using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Machines;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Machines;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.UnitTests.Services.Machines.HealthCheck;

namespace Squid.UnitTests.Services.Machines;

public class MachineHealthCheckServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Mock<IMachineDataProvider> _machineDataProvider = new();
    private readonly Mock<IMachinePolicyDataProvider> _policyDataProvider = new();
    private readonly Mock<ITransportRegistry> _transportRegistry = new();
    private readonly Mock<IDeploymentTransport> _transport = new();
    private readonly Mock<IHealthCheckStrategy> _healthChecker = new();
    private readonly HealthCheckTestHost _host;
    private readonly MachineHealthCheckService _service;

    public MachineHealthCheckServiceTests()
    {
        _machineDataProvider.RecordsHealth();
        _transport.Setup(t => t.HealthChecker).Returns(_healthChecker.Object);
        _transport.Setup(t => t.CommunicationStyle).Returns(CommunicationStyle.KubernetesApi);
        _transportRegistry.Setup(r => r.Resolve(It.IsAny<CommunicationStyle>())).Returns(_transport.Object);
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(true, "ok"));
        _host = new HealthCheckTestHost(_machineDataProvider.Object, _policyDataProvider.Object, _transportRegistry.Object, HealthCheckTestHost.PassthroughRedis().Object);
        _service = _host.Service;
    }

    // ========================================================================
    // Manual trigger — ManualHealthCheckAsync (no policy, always runs)
    // ========================================================================

    [Fact]
    public async Task RunHealthCheck_DelegatesToHealthChecker()
    {
        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        _healthChecker.Verify(h => h.CheckHealthAsync(machine, It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), true), Times.Once);
    }

    [Fact]
    public async Task RunHealthCheck_NullHealthChecker_RecordsUnavailable()
    {
        _transport.Setup(t => t.HealthChecker).Returns((IHealthCheckStrategy)null);

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
        machine.HealthDetail.ShouldContain("No health checker");
    }

    [Fact]
    public async Task RunHealthCheck_IgnoresPolicy_AlwaysExecutes()
    {
        // Machine has policy, but manual trigger should not load health check schedule policy
        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi, machinePolicyId: 1);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        _healthChecker.Verify(h => h.CheckHealthAsync(machine, It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task RunHealthCheck_ScriptSucceeds_RecordsHealthy()
    {
        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Healthy);
        machine.HealthLastChecked.ShouldNotBeNull();
    }

    [Fact]
    public async Task RunHealthCheck_UnhealthyResult_RecordsUnavailable()
    {
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(false, "connection refused"));

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
    }

    [Fact]
    public async Task RunHealthCheck_DisabledMachine_Skips()
    {
        var machine = new Machine { Id = 1, Name = "disabled", IsDisabled = true };
        _machineDataProvider.Setup(p => p.GetMachinesByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        await _service.ManualHealthCheckAsync(1);

        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task RunHealthCheck_MachineNotFound_ReturnsStructuredErrorCode()
    {
        // H3 — manual health check returns a structured ManualHealthCheckResult
        // instead of throwing. The thrown InvalidOperationException pre-H3 gave
        // the FE a generic 500; the structured result lets the UI render an
        // actionable "machine #999 doesn't exist" error.
        _machineDataProvider.Setup(p => p.GetMachinesByIdAsync(999, It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);

        var result = await _service.ManualHealthCheckAsync(999);

        result.Successful.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.MachineNotFound);
        result.Detail.ShouldContain("999");
    }

    // ========================================================================
    // H3 — ManualHealthCheckResult structured outcomes
    //
    // Operator-visible motivator: in 1.7.x the FE got an empty success/fail
    // signal from the health-check endpoint and couldn't tell what the active
    // probe found OR what to do when it failed. H3 returns a structured
    // result with AgentVersion / Os / ErrorCode so the UI can render
    // actionable next steps. Pin each outcome with a dedicated test.
    // ========================================================================

    [Fact]
    public async Task ManualHealthCheck_ProbeSucceeds_ReturnsSuccessfulResultWithDetail()
    {
        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        var result = await _service.ManualHealthCheckAsync(machine.Id);

        result.Successful.ShouldBeTrue();
        result.ErrorCode.ShouldBeNull(
            customMessage: "Successful probe MUST have null ErrorCode — FE branches on null/non-null to decide whether to show error UI.");
        result.Detail.ShouldBe("ok");
        result.CheckedAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddSeconds(-10));
    }

    [Fact]
    public async Task ManualHealthCheck_DisabledMachine_ReturnsMachineDisabledErrorCode()
    {
        var machine = new Machine { Id = 5, Name = "disabled-host", IsDisabled = true };
        _machineDataProvider.Setup(p => p.GetMachinesByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        var result = await _service.ManualHealthCheckAsync(5);

        result.Successful.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.MachineDisabled);
        result.Detail.ShouldContain("disabled", Case.Insensitive);
        result.Detail.ShouldContain("disabled-host",
            customMessage: "Detail MUST include the machine name so the operator can identify which one without consulting another screen.");
    }

    [Fact]
    public async Task ManualHealthCheck_NoHealthChecker_ReturnsNoHealthCheckerErrorCode()
    {
        // Transport exists but doesn't have an IHealthCheckStrategy (e.g. an
        // SSH transport that doesn't support active probes). H3 surfaces this
        // distinctly from "agent unreachable" — operator knows it's a server-
        // side capability gap, not a network issue.
        _transport.Setup(t => t.HealthChecker).Returns((IHealthCheckStrategy)null);

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        var result = await _service.ManualHealthCheckAsync(machine.Id);

        result.Successful.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.NoHealthChecker);
        result.Detail.ShouldContain("No health checker");
    }

    [Fact]
    public async Task ManualHealthCheck_HalibutProbeFails_ReturnsAgentUnreachableErrorCode()
    {
        // Halibut RPC timed out / connection refused / agent process down →
        // strategy returns Healthy=false. H3 maps to agent_unreachable so the
        // FE can render the operator-actionable "check network, check agent
        // service" hint vs. confusing them with a generic "health check failed".
        _healthChecker.Setup(h => h.CheckHealthAsync(
                It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(),
                It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(false, "Halibut: connection refused"));

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        var result = await _service.ManualHealthCheckAsync(machine.Id);

        result.Successful.ShouldBeFalse();
        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.AgentUnreachable,
            customMessage: "Failed Halibut probe MUST map to agent_unreachable — FE shows the operator a network / agent-service diagnostic, not a generic 500.");
        result.Detail.ShouldContain("connection refused");
    }

    [Fact]
    public async Task ManualHealthCheck_ProbeFails_ExpectedToBeOnline_ReturnsAgentUnreachable()
    {
        // Default machine-policy connectivity behaviour: an offline agent is a genuine
        // failure (today's behaviour, preserved).
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(false, "connection refused"));

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi, machinePolicyId: 1);
        SetupMachineById(machine);
        SetupConnectivityPolicy(1, MachineConnectivityBehavior.ExpectedToBeOnline);

        var result = await _service.ManualHealthCheckAsync(machine.Id);

        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.AgentUnreachable);
    }

    [Fact]
    public async Task ManualHealthCheck_ProbeFails_MayBeOffline_ReturnsOfflineTolerated()
    {
        // MayBeOfflineAndCanBeSkipped: an offline agent is expected (elastic / transient
        // target) — reported as the benign offline_tolerated, not a hard failure.
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(false, "connection refused"));

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi, machinePolicyId: 1);
        SetupMachineById(machine);
        SetupConnectivityPolicy(1, MachineConnectivityBehavior.MayBeOfflineAndCanBeSkipped);

        var result = await _service.ManualHealthCheckAsync(machine.Id);

        result.ErrorCode.ShouldBe(ManualHealthCheckErrorCodes.OfflineTolerated,
            customMessage: "MayBeOfflineAndCanBeSkipped MUST report the benign offline_tolerated so the FE renders 'offline (expected)' rather than a hard agent_unreachable error.");
    }

    [Fact]
    public async Task RunHealthCheck_NoTransport_RecordsUnavailable()
    {
        _transportRegistry.Setup(r => r.Resolve(It.IsAny<CommunicationStyle>())).Returns((IDeploymentTransport)null);

        var machine = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        SetupMachineById(machine);

        await _service.ManualHealthCheckAsync(machine.Id);

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
    }

    // ========================================================================
    // Recurring job — AutoHealthCheckForAllAsync (policy-driven)
    // ========================================================================

    [Fact]
    public async Task RunHealthCheckForAll_NeverChecked_ExecutesHealthCheck()
    {
        var machine = CreateActiveMachine(healthLastChecked: null);
        SetupMachineList(machine);

        await _service.AutoHealthCheckForAllAsync();

        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task RunHealthCheckForAll_CheckedRecentlyWithDefaultInterval_Skips()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-30));
        SetupMachineList(machine);

        await _service.AutoHealthCheckForAllAsync();

        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task RunHealthCheckForAll_CheckedOverAnHourAgoWithDefaultInterval_Executes()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-61));
        SetupMachineList(machine);

        await _service.AutoHealthCheckForAllAsync();

        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Once);
    }

    [Theory]
    [InlineData(300, -4, false)]   // 5min interval, checked 4min ago → skip
    [InlineData(300, -6, true)]    // 5min interval, checked 6min ago → execute
    [InlineData(7200, -100, false)] // 2hr interval, checked 100min ago → skip
    [InlineData(7200, -121, true)]  // 2hr interval, checked 121min ago → execute
    public async Task RunHealthCheckForAll_CustomPolicyInterval_RespectsInterval(int intervalSeconds, int minutesAgo, bool shouldExecute)
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(minutesAgo), machinePolicyId: 1);
        SetupMachineList(machine);
        SetupPolicy(1, intervalSeconds);

        await _service.AutoHealthCheckForAllAsync();

        var expected = shouldExecute ? Times.Once() : Times.Never();
        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), expected);
    }

    [Fact]
    public void IsHealthCheckDue_Expired_ReturnsTrue()
    {
        MachineHealthCheckService.IsHealthCheckDue(DateTime.UtcNow.AddHours(-2), 3600).ShouldBeTrue();
    }

    [Fact]
    public void IsHealthCheckDue_NotExpired_ReturnsFalse()
    {
        MachineHealthCheckService.IsHealthCheckDue(DateTime.UtcNow.AddMinutes(-30), 3600).ShouldBeFalse();
    }

    // ========================================================================
    // ShouldRunHealthCheck — schedule type enum
    // ========================================================================

    [Fact]
    public void ShouldRunHealthCheck_NullPolicy_DefaultsToInterval()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-61));

        MachineHealthCheckService.ShouldRunHealthCheck(machine, null).ShouldBeTrue();
    }

    [Fact]
    public void ShouldRunHealthCheck_NullPolicy_NeverChecked_ReturnsTrue()
    {
        var machine = CreateActiveMachine(healthLastChecked: null);

        MachineHealthCheckService.ShouldRunHealthCheck(machine, null).ShouldBeTrue();
    }

    [Fact]
    public void ShouldRunHealthCheck_NullPolicy_RecentlyChecked_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-30));

        MachineHealthCheckService.ShouldRunHealthCheck(machine, null).ShouldBeFalse();
    }

    [Fact]
    public void ShouldRunHealthCheck_ExplicitInterval_RespectsIntervalSeconds()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-31));
        var policy = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Interval,
            HealthCheckIntervalSeconds = 1800 // 30 minutes
        };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeTrue();
    }

    [Fact]
    public void ShouldRunHealthCheck_ExplicitInterval_NotDue_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddMinutes(-10));
        var policy = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Interval,
            HealthCheckIntervalSeconds = 1800
        };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeFalse();
    }

    [Fact]
    public void ShouldRunHealthCheck_ScheduleTypeNever_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: null);
        var policy = new MachineHealthCheckPolicyDto { HealthCheckScheduleType = HealthCheckScheduleType.Never };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeFalse();
    }

    [Fact]
    public void ShouldRunHealthCheck_ScheduleTypeNever_EvenWhenOverdue_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddDays(-30));
        var policy = new MachineHealthCheckPolicyDto { HealthCheckScheduleType = HealthCheckScheduleType.Never };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeFalse();
    }

    [Fact]
    public void ShouldRunHealthCheck_ScheduleTypeCron_Due_ReturnsTrue()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddHours(-2));
        var policy = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Cron,
            HealthCheckCronExpression = "* * * * *" // every minute
        };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeTrue();
    }

    [Fact]
    public void ShouldRunHealthCheck_ScheduleTypeCron_NotDue_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow);
        var policy = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Cron,
            HealthCheckCronExpression = "0 0 1 1 *" // once a year
        };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeFalse();
    }

    [Fact]
    public void ShouldRunHealthCheck_ScheduleTypeCron_NullExpression_ReturnsFalse()
    {
        var machine = CreateActiveMachine(healthLastChecked: DateTime.UtcNow.AddHours(-2));
        var policy = new MachineHealthCheckPolicyDto
        {
            HealthCheckScheduleType = HealthCheckScheduleType.Cron,
            HealthCheckCronExpression = null
        };

        MachineHealthCheckService.ShouldRunHealthCheck(machine, policy).ShouldBeFalse();
    }

    // ========================================================================
    // IsCronDue — edge cases
    // ========================================================================

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void IsCronDue_EmptyOrWhitespace_ReturnsFalse(string cronExpr)
    {
        MachineHealthCheckService.IsCronDue(DateTime.UtcNow.AddHours(-1), cronExpr).ShouldBeFalse();
    }

    [Fact]
    public void IsCronDue_InvalidCronExpression_ReturnsFalse()
    {
        MachineHealthCheckService.IsCronDue(DateTime.UtcNow.AddHours(-1), "not a valid cron").ShouldBeFalse();
    }

    [Fact]
    public void IsCronDue_LastCheckedInFuture_ReturnsFalse()
    {
        MachineHealthCheckService.IsCronDue(DateTime.UtcNow.AddDays(1), "* * * * *").ShouldBeFalse();
    }

    // ========================================================================
    // Recurring job — delegates to health checker (all types)
    // ========================================================================

    [Fact]
    public async Task RunHealthCheckForAll_DelegatesToHealthChecker_RecordsHealthy()
    {
        var machine = CreateActiveMachine(machinePolicyId: 1);
        SetupMachineList(machine);
        SetupPolicy(1, 0);

        await _service.AutoHealthCheckForAllAsync();

        _healthChecker.Verify(h => h.CheckHealthAsync(machine, It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()), Times.Once);
        machine.HealthStatus.ShouldBe(MachineHealthStatus.Healthy);
    }

    [Fact]
    public async Task RunHealthCheckForAll_UnhealthyResult_RecordsUnavailable()
    {
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .ReturnsAsync(new HealthCheckResult(false, "ClusterUrl is empty"));

        var machine = CreateActiveMachine(machinePolicyId: 1);
        SetupMachineList(machine);
        SetupPolicy(1, 0);

        await _service.AutoHealthCheckForAllAsync();

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
        machine.HealthDetail.ShouldContain("ClusterUrl is empty");
    }

    [Fact]
    public async Task RunHealthCheckForAll_NullHealthChecker_RecordsUnavailable()
    {
        _transport.Setup(t => t.HealthChecker).Returns((IHealthCheckStrategy)null);

        var machine = CreateActiveMachine(machinePolicyId: 1);
        SetupMachineList(machine);
        SetupPolicy(1, 0);

        await _service.AutoHealthCheckForAllAsync();

        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
    }

    // ========================================================================
    // Recurring job — error handling
    // ========================================================================

    [Fact]
    public async Task RunHealthCheckForAll_ExceptionOnOneMachine_ContinuesOthers()
    {
        var machine1 = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        var machine2 = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        machine1.Id = 1;
        machine1.Name = "machine1";
        machine2.Id = 2;
        machine2.Name = "machine2";

        SetupMachineList(machine1, machine2);

        // Keyed by machine, not call order: the sweep probes machines in parallel.
        _healthChecker.Setup(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), It.IsAny<bool>()))
            .Returns<Machine, MachineConnectivityPolicyDto, CancellationToken, MachineHealthCheckPolicyDto, bool>((m, _, _, _, _) =>
                m.Id == 1 ? throw new TimeoutException("connection timeout") : Task.FromResult(new HealthCheckResult(true, "ok")));

        await _service.AutoHealthCheckForAllAsync();

        machine1.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
        machine2.HealthStatus.ShouldBe(MachineHealthStatus.Healthy);
    }

    [Fact]
    public async Task AutoHealthCheck_CheckHealthCalledPerMachine()
    {
        var machine1 = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        var machine2 = CreateActiveMachineWithEndpoint(CommunicationStyle.KubernetesApi);
        machine1.Id = 1;
        machine1.Name = "machine1";
        machine2.Id = 2;
        machine2.Name = "machine2";

        SetupMachineList(machine1, machine2);

        await _service.AutoHealthCheckForAllAsync();

        _healthChecker.Verify(h => h.CheckHealthAsync(It.IsAny<Machine>(), It.IsAny<MachineConnectivityPolicyDto>(), It.IsAny<CancellationToken>(), It.IsAny<MachineHealthCheckPolicyDto>(), false), Times.Exactly(2));
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    private static Machine CreateActiveMachine(DateTime? healthLastChecked = null, int? machinePolicyId = null)
    {
        return new Machine
        {
            Id = 1,
            Name = "test-machine",
            IsDisabled = false,
            HealthLastChecked = healthLastChecked,
            MachinePolicyId = machinePolicyId,
            Endpoint = """{"communicationStyle":"KubernetesApi"}"""
        };
    }

    private static Machine CreateActiveMachineWithEndpoint(CommunicationStyle style, int? machinePolicyId = null)
    {
        return new Machine
        {
            Id = 1,
            Name = "test-machine",
            IsDisabled = false,
            MachinePolicyId = machinePolicyId,
            Endpoint = $$$"""{"communicationStyle":"{{{style}}}"}"""
        };
    }

    private void SetupMachineById(Machine machine)
    {
        _machineDataProvider.Setup(p => p.GetMachinesByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);
    }

    private void SetupMachineList(params Machine[] machines)
    {
        // The health-check sweep lists every space's machines, least recently checked first.
        _machineDataProvider.Setup(p => p.GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(machines.ToList());

        // The sweep re-loads each due machine by id in its own scope.
        foreach (var machine in machines)
            SetupMachineById(machine);
    }

    private void SetupPolicy(int policyId, int intervalSeconds)
    {
        var healthPolicy = new MachineHealthCheckPolicyDto { HealthCheckIntervalSeconds = intervalSeconds };
        var policyJson = JsonSerializer.Serialize(healthPolicy, JsonOptions);

        _policyDataProvider.Setup(p => p.GetByIdAsync(policyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = policyId, MachineHealthCheckPolicy = policyJson });
    }

    private void SetupConnectivityPolicy(int policyId, MachineConnectivityBehavior behavior)
    {
        var connectivity = new MachineConnectivityPolicyDto { MachineConnectivityBehavior = behavior };
        var policyJson = JsonSerializer.Serialize(connectivity, JsonOptions);

        _policyDataProvider.Setup(p => p.GetByIdAsync(policyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachinePolicy { Id = policyId, MachineConnectivityPolicy = policyJson });
    }
}
