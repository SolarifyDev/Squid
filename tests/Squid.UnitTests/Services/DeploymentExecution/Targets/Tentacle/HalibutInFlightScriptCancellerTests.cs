using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Halibut.Exceptions;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Tentacle.Dispatchers;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Machines;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.DeploymentExecution.Targets.Tentacle;

/// <summary>
/// Fidelity: HIGH for the canceller and the dispatch seam (real <see cref="ScriptDispatcherSelector"/>, real V1 / V2 dispatchers and sessions, the real
/// retry decorators); only the agents (wire) and the two data providers are faked. A pause leaves the agent script running; cancelling the paused
/// task afterwards must send each recorded ticket a CancelScript in the dialect it was started with, and an agent that is down must never hold the
/// cancel hostage.
/// </summary>
public class HalibutInFlightScriptCancellerTests
{
    private const int TaskId = 7;

    private readonly List<string> _events = new();
    private readonly Mock<IInFlightScriptStore> _store = new();
    private readonly Mock<IMachineDataProvider> _machines = new();

    [Theory]
    [InlineData(false, false, "running", "completed", true)]
    [InlineData(true, false, "running", "completed", true)]
    [InlineData(false, true, "running", "completed", true)]
    [InlineData(true, true, "running", "completed", true)]
    [InlineData(false, false, "unknown", "completed", false)]
    [InlineData(true, false, "unknown", "completed", false)]
    [InlineData(false, false, "pending", "completed", false)]
    [InlineData(true, false, "pending", "completed", false)]
    [InlineData(false, false, "other-ticket", "completed", false)]
    [InlineData(true, false, "other-ticket", "completed", false)]
    [InlineData(false, false, "running", "unknown", false)]
    [InlineData(true, false, "running", "unknown", false)]
    [InlineData(true, false, "running", "lost", false)]
    [InlineData(false, false, "running", "other-ticket", false)]
    [InlineData(true, false, "running", "other-ticket", false)]
    public async Task LegacyAgent_RequiresAKnownTicketBeforeCancelAndAMatchingCompletedReply(bool v2, bool oldCheckpoint, string probe, string reply, bool stopped)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "ticket", v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = oldCheckpoint ? null : new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD") { StopProofRequired = false }
        });
        Machines(1);
        var v1Agent = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1Agent.Setup(a => a.GetStatusAsync(It.IsAny<ScriptStatusRequest>())).ReturnsAsync(LegacyV1(probe));
        v1Agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>())).ReturnsAsync(LegacyV1(reply));
        var v2Agent = new Mock<IAsyncScriptServiceV2>(MockBehavior.Strict);
        v2Agent.Setup(a => a.GetStatusAsync(It.IsAny<ScriptStatusRequestV2>())).ReturnsAsync(LegacyV2(probe));
        v2Agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommandV2>())).ReturnsAsync(LegacyV2(reply));
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = v2 ? V2Agent() : V1OnlyAgent() };

        (await Canceller(v1Agent.Object, v2Agent.Object, refresher: refresher).TryCancelAllAsync(TaskId)).ShouldBe(stopped);
        refresher.RefreshCalls.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MacOSLegacyTicket_StillSendsCancel_ButDoesNotTreatUnverifiedReplyAsStopped(bool v2)
    {
        const string ticket = "macos-existing-ticket";
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), ticket, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
        });
        Machines(1);
        var v1Agent = new FakeV1Agent(_events);
        var v2Agent = new FakeV2Agent(_events);
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities
            {
                Os = AgentOperatingSystems.MacOS,
                SupportedServices = v2 ? V2Agent().SupportedServices : V1OnlyAgent().SupportedServices
            }
        };

        (await Canceller(v1Agent, v2Agent, refresher: refresher).TryCancelAllAsync(TaskId)).ShouldBeFalse();

        _events.ShouldContain($"{(v2 ? "V2" : "V1")}.Cancel:{ticket}");
        _events.ShouldNotContain(item => item.Contains("GetStatus", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, "required")]
    [InlineData(true, "required")]
    [InlineData(false, "epoch")]
    [InlineData(true, "epoch")]
    [InlineData(false, "live-proof")]
    [InlineData(true, "live-proof")]
    [InlineData(false, "unavailable")]
    [InlineData(true, "unavailable")]
    public async Task MissingStopProof_CannotBypassRecordedOrLiveSecurityRequirements(bool v2, string requirement)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "ticket", v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = requirement == "required" ? true : null,
                StopFenceEpoch = requirement == "epoch" ? "original-epoch" : null
            }
        });
        var v1Agent = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1Agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>())).ReturnsAsync(LegacyV1("completed"));
        var v2Agent = new Mock<IAsyncScriptServiceV2>(MockBehavior.Strict);
        v2Agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommandV2>())).ReturnsAsync(LegacyV2("completed"));
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = requirement switch
            {
                // The published proof-capable Agent predates FencedStart.
                "live-proof" => new MachineRuntimeCapabilities { SupportedServices = ["IScriptService/v1", ScriptServiceCapabilities.StopFenceEpochPrefix + "epoch"] },
                "unavailable" => null,
                _ => V1OnlyAgent()
            }
        };

        (await Canceller(v1Agent.Object, v2Agent.Object, refresher: refresher).TryCancelAllAsync(TaskId)).ShouldBeFalse();
        v1Agent.Verify(a => a.GetStatusAsync(It.IsAny<ScriptStatusRequest>()), Times.Never);
        v2Agent.Verify(a => a.GetStatusAsync(It.IsAny<ScriptStatusRequestV2>()), Times.Never);
    }

    private static ScriptStatusResponse LegacyV1(string state) => new(new ScriptTicket(state == "other-ticket" ? "other" : "ticket"),
        state is "running" or "other-ticket" ? ProcessState.Running : state == "pending" ? ProcessState.Pending : ProcessState.Complete,
        state == "unknown" ? ScriptExitCodes.UnknownResult : ScriptExitCodes.Canceled, [], 0);

    private static ScriptStatusResponseV2 LegacyV2(string state) => new(new ScriptTicket(state == "other-ticket" ? "other" : "ticket"),
        state switch { "running" => ScriptStateV2.Running, "pending" => ScriptStateV2.Pending, "unknown" => ScriptStateV2.UnknownTicket,
            "lost" => ScriptStateV2.ResultLost, _ => ScriptStateV2.Completed }, ScriptExitCodes.Canceled, [], 0);

    [Theory]
    [InlineData(false, "missing", false)]
    [InlineData(true, "missing", false)]
    [InlineData(false, "wrong-epoch", false)]
    [InlineData(true, "wrong-epoch", false)]
    [InlineData(false, "wrong-ticket", false)]
    [InlineData(true, "wrong-ticket", false)]
    [InlineData(false, "matching-epoch", true)]
    [InlineData(true, "matching-epoch", true)]
    [InlineData(false, "known-ticket", true)]
    [InlineData(true, "known-ticket", true)]
    public async Task ProofCapableAgent_StillRequiresValidStopEvidence(bool v2, string evidence, bool stopped)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "ticket", v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = true, StopFenceEpoch = "original-epoch"
            }
        });
        var ticket = new ScriptTicket(evidence == "wrong-ticket" ? "other-ticket" : "ticket");
        var confirmed = evidence != "missing";
        var known = evidence is "known-ticket" or "wrong-ticket";
        var epoch = evidence == "matching-epoch" ? "original-epoch" : "replacement-epoch";
        var v1 = new Mock<IAsyncScriptService>();
        v1.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>())).ReturnsAsync(
            new ScriptStatusResponse(ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            { StopConfirmed = confirmed, KnownTicketStopConfirmed = known, StartFenceEpoch = epoch });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            { StopConfirmed = confirmed, KnownTicketStopConfirmed = known, StartFenceEpoch = epoch })
        };
        // Even a live legacy answer cannot weaken the persisted proof requirement.
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent() };

        (await Canceller(v1.Object, v2Agent, refresher: refresher).TryCancelAllAsync(TaskId)).ShouldBe(stopped);
        refresher.RefreshCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalDeployment_OnFencedStartAgent_UnreachedOrEvictedTicket_SucceedsAndClearsCheckpoint(bool v2)
    {
        var slot = new DispatchSlot(1, 10, 100);
        const string ticketId = "normal-deploy-unreached";
        Recorded(new InFlightScript(slot, ticketId, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        });
        var agentEpoch = Guid.NewGuid().ToString("N");
        var services = new List<string> { "IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + agentEpoch };
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities { Os = AgentOperatingSystems.Linux, SupportedServices = services }
        };
        var v1 = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1.Setup(a => a.CancelScriptAsync(It.Is<CancelScriptCommand>(c => c.Ticket.TaskId == ticketId)))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = true,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = agentEpoch
            });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(new ScriptTicket(ticketId), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = true,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = agentEpoch
            })
        };

        var canceller = Canceller(v1.Object, v2Agent, refresher: refresher);
        (await canceller.TryCancelAllAsync(TaskId)).ShouldBeTrue();
        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBeTrue();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slot, ticketId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalDeployment_OnMacOSAgent_UnverifiedCompletedStop_SucceedsAndClearsCheckpoint(bool v2)
    {
        var slot = new DispatchSlot(1, 10, 100);
        const string ticketId = "normal-deploy-macos";
        Recorded(new InFlightScript(slot, ticketId, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        });
        var agentEpoch = Guid.NewGuid().ToString("N");
        var services = new List<string> { "IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + agentEpoch };
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities { Os = AgentOperatingSystems.MacOS, SupportedServices = services }
        };
        var v1 = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1.Setup(a => a.CancelScriptAsync(It.Is<CancelScriptCommand>(c => c.Ticket.TaskId == ticketId)))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = false,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = null
            });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(new ScriptTicket(ticketId), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = false,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = null
            })
        };

        var canceller = Canceller(v1.Object, v2Agent, refresher: refresher);
        (await canceller.TryCancelAllAsync(TaskId)).ShouldBeTrue();
        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBeTrue();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slot, ticketId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalDeployment_OnKubernetesAgentWithoutPatchPods_UnverifiedCompletedStop_SucceedsAndClearsCheckpoint(bool v2)
    {
        var slot = new DispatchSlot(1, 10, 100);
        const string ticketId = "normal-deploy-k8s-no-patch";
        Recorded(new InFlightScript(slot, ticketId, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        });
        var agentEpoch = Guid.NewGuid().ToString("N");
        var services = new List<string> { "IScriptService/v1", ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + agentEpoch };
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities
            {
                Os = AgentOperatingSystems.Linux,
                ScriptPodMode = "ScriptPod",
                CanPatchKubernetesPods = false,
                SupportedServices = services
            }
        };
        var v1 = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1.Setup(a => a.CancelScriptAsync(It.Is<CancelScriptCommand>(c => c.Ticket.TaskId == ticketId)))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0));
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(new ScriptTicket(ticketId), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0))
        };

        var canceller = Canceller(v1.Object, v2Agent, refresher: refresher);
        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBeTrue();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slot, ticketId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, "wrong-ticket")]
    [InlineData(true, "wrong-ticket")]
    [InlineData(false, "unconfirmed-linux")]
    [InlineData(true, "unconfirmed-linux")]
    [InlineData(false, "bare-stop-without-epoch")]
    [InlineData(true, "bare-stop-without-epoch")]
    public async Task NormalDeployment_StillRejectsWrongTicketOrUnconfirmedNonMacOSFencedReply(bool v2, string scenario)
    {
        var slot = new DispatchSlot(1, 10, 100);
        const string ticketId = "normal-deploy-ticket";
        Recorded(new InFlightScript(slot, ticketId, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = false,
                StopFenceEpoch = null
            }
        });
        var agentEpoch = Guid.NewGuid().ToString("N");
        var services = new List<string> { "IScriptService/v1" };
        if (scenario != "bare-stop-without-epoch")
        {
            services.Add(ScriptServiceCapabilities.FencedStart);
            services.Add(ScriptServiceCapabilities.StopFenceEpochPrefix + agentEpoch);
        }
        if (v2) services.Add(ScriptServiceCapabilities.V2);
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities
            {
                Os = scenario == "wrong-ticket" ? AgentOperatingSystems.MacOS : AgentOperatingSystems.Linux,
                SupportedServices = services
            }
        };
        var replyTicket = new ScriptTicket(scenario == "wrong-ticket" ? "other-ticket" : ticketId);
        var stopConfirmed = scenario == "bare-stop-without-epoch";
        var v1 = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1.Setup(a => a.GetStatusAsync(It.IsAny<ScriptStatusRequest>()))
            .ReturnsAsync(new ScriptStatusResponse(new ScriptTicket(ticketId), ProcessState.Complete, ScriptExitCodes.UnknownResult, [], 0));
        v1.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>()))
            .ReturnsAsync(new ScriptStatusResponse(replyTicket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = stopConfirmed,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = null
            });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(replyTicket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = stopConfirmed,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = null
            })
        };

        (await Canceller(v1.Object, v2Agent, refresher: refresher).TryCancelAllAndClearAsync(TaskId)).ShouldBeFalse();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, It.IsAny<DispatchSlot>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, "unconfirmed-macos")]
    [InlineData(true, "unconfirmed-macos")]
    [InlineData(false, "mismatched-epoch")]
    [InlineData(true, "mismatched-epoch")]
    public async Task Runbook_WithStopProofRequired_StillRejectsUnconfirmedOrMismatchedEpochAndRetainsCheckpoint(bool v2, string scenario)
    {
        var slot = new DispatchSlot(1, 10, 100);
        const string ticketId = "runbook-strict-ticket";
        Recorded(new InFlightScript(slot, ticketId, v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
            {
                StopProofRequired = true,
                StopFenceEpoch = "runbook-dispatch-epoch"
            }
        });
        var refresher = new FakeCapabilitiesRefresher(_events)
        {
            AgentAnswer = new MachineRuntimeCapabilities
            {
                Os = scenario == "unconfirmed-macos" ? AgentOperatingSystems.MacOS : AgentOperatingSystems.Linux,
                SupportedServices = ["IScriptService/v1", ScriptServiceCapabilities.V2, ScriptServiceCapabilities.FencedStart, ScriptServiceCapabilities.StopFenceEpochPrefix + "other-epoch"]
            }
        };
        var stopConfirmed = scenario == "mismatched-epoch";
        var fenceEpoch = scenario == "mismatched-epoch" ? "other-epoch" : null;
        var v1 = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        v1.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>()))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = stopConfirmed,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = fenceEpoch
            });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(new ScriptTicket(ticketId), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = stopConfirmed,
                KnownTicketStopConfirmed = false,
                StartFenceEpoch = fenceEpoch
            })
        };

        (await Canceller(v1.Object, v2Agent, refresher: refresher).TryCancelAllAndClearAsync(TaskId)).ShouldBeFalse();
        refresher.RefreshCalls.ShouldBe(0);
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, It.IsAny<DispatchSlot>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EachRecordedTicket_GetsACancel_InTheDialectItWasStartedWith()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v1-ticket", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(2, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1, 2);

        await Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId);

        _events.ShouldBe(["V1.Cancel:v1-ticket", "V2.Cancel:v2-ticket"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(false, null, "current", false)]
    [InlineData(false, "previous", "current", false)]
    [InlineData(false, "current", "current", true)]
    [InlineData(true, null, "current", false)]
    [InlineData(true, "previous", "current", false)]
    [InlineData(true, "current", "current", true)]
    public async Task FenceWithoutKnownExecution_RequiresTheEpochFromDispatch(bool v2, string recordedEpoch, string responseEpoch, bool stopped)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "same-ticket", v2 ? ScriptProtocolVersion.V2 : ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD") { StopFenceEpoch = recordedEpoch }
        });
        var agent = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>()))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = true, StartFenceEpoch = responseEpoch
            });
        var v2Agent = new FakeV2Agent(_events)
        {
            CancelAnswer = Task.FromResult(new ScriptStatusResponseV2(new ScriptTicket("same-ticket"), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
            {
                StopConfirmed = true, StartFenceEpoch = responseEpoch
            })
        };

        (await Canceller(agent.Object, v2Agent).TryCancelAllAsync(TaskId)).ShouldBe(stopped);
    }

    [Theory]
    [InlineData(ScriptExitCodes.Canceled, false, false, false)]
    [InlineData(ScriptExitCodes.UnknownResult, false, false, false)]
    [InlineData(ScriptExitCodes.Canceled, true, false, false)]
    [InlineData(ScriptExitCodes.Canceled, true, true, true)]
    public async Task OrdinaryCancellation_RequiresCurrentKnownTicketStopProof(int exitCode, bool confirmed, bool known, bool stopped)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v1-ticket", ScriptProtocolVersion.V1)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
        });
        var agent = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        agent.Setup(a => a.CancelScriptAsync(It.Is<CancelScriptCommand>(c => c.Ticket.TaskId == "v1-ticket")))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, exitCode, [], 0)
            {
                StopConfirmed = confirmed,
                KnownTicketStopConfirmed = known
            });

        (await Canceller(agent.Object, new FakeV2Agent(_events)).TryCancelAllAsync(TaskId)).ShouldBe(stopped);
        _machines.Verify(m => m.GetMachinesByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task V2Cancellation_RequiresCurrentKnownTicketStopProof(bool known, bool stopped)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2)
        {
            Endpoint = new ScriptDispatchEndpoint("https://original.test:10933/", "AABBCCDD")
        });
        var response = new ScriptStatusResponseV2(new ScriptTicket("v2-ticket"), ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
        {
            StopConfirmed = true,
            KnownTicketStopConfirmed = known
        };
        var agent = new FakeV2Agent(_events) { CancelAnswer = Task.FromResult(response) };

        (await Canceller(new FakeV1Agent(_events), agent).TryCancelAllAsync(TaskId)).ShouldBe(stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunbookCancellation_PersistsAnEmptyLedgerOnlyAfterEveryStopIsVerified(bool lastStopConfirmed)
    {
        var first = new InFlightScript(new DispatchSlot(1, 10, 100), "first", ScriptProtocolVersion.V1);
        var last = new InFlightScript(new DispatchSlot(1, 10, 101), "last", ScriptProtocolVersion.V1);
        Recorded(first, last);
        Machines(1);
        var agent = new Mock<IAsyncScriptService>();
        agent.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>()))
            .ReturnsAsync((CancelScriptCommand command) =>
            {
                var confirmed = command.Ticket.TaskId == first.Ticket || lastStopConfirmed;
                return new ScriptStatusResponse(command.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0)
                {
                    StopConfirmed = confirmed,
                    KnownTicketStopConfirmed = confirmed
                };
            });

        var canceller = Canceller(agent.Object, new FakeV2Agent(_events));
        (await canceller.TryCancelAllAsync(TaskId)).ShouldBe(lastStopConfirmed);
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, It.IsAny<DispatchSlot>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBe(lastStopConfirmed);
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, first.Slot, first.Ticket, It.IsAny<CancellationToken>()), Times.Once());
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, last.Slot, last.Ticket, It.IsAny<CancellationToken>()), lastStopConfirmed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task TryCancelAllAndClear_PartialMultiTargetFailure_ClearsConfirmedTargetAndPreventsEpochWedgeOnRetry()
    {
        var slotA = new DispatchSlot(1, 10, 100);
        var slotB = new DispatchSlot(2, 10, 100);
        var scriptA = new InFlightScript(slotA, "ticket-a", ScriptProtocolVersion.V2)
        {
            Endpoint = new ScriptDispatchEndpoint("https://agent-a.test:10933/", "AAAA1111")
            {
                StopProofRequired = true,
                StopFenceEpoch = "epoch-a-1"
            }
        };
        var scriptB = new InFlightScript(slotB, "ticket-b", ScriptProtocolVersion.V2)
        {
            Endpoint = new ScriptDispatchEndpoint("https://agent-b.test:10933/", "BBBB2222")
            {
                StopProofRequired = true,
                StopFenceEpoch = "epoch-b-1"
            }
        };

        var ledger = new List<InFlightScript> { scriptA, scriptB };
        _store.Setup(s => s.ListAsync(TaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ledger.ToList());
        _store.Setup(s => s.ClearIfCurrentAsync(TaskId, It.IsAny<DispatchSlot>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<int, DispatchSlot, string, CancellationToken>((_, slot, ticket, _) =>
                ledger.RemoveAll(s => s.Slot == slot && s.Ticket == ticket))
            .Returns(Task.CompletedTask);

        var agentARestarted = false;
        var agentBReachable = false;
        var v2 = new Mock<IAsyncScriptServiceV2>();
        v2.Setup(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommandV2>()))
            .ReturnsAsync((CancelScriptCommandV2 cmd) =>
            {
                if (cmd.Ticket.TaskId == scriptA.Ticket)
                {
                    if (agentARestarted)
                    {
                        return new ScriptStatusResponseV2(cmd.Ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
                        {
                            StopConfirmed = true,
                            KnownTicketStopConfirmed = false,
                            StartFenceEpoch = "epoch-a-restarted"
                        };
                    }

                    return new ScriptStatusResponseV2(cmd.Ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = true,
                        StartFenceEpoch = "epoch-a-1"
                    };
                }

                if (!agentBReachable)
                    throw new HalibutClientException("agent-b unreachable");

                return new ScriptStatusResponseV2(cmd.Ticket, ScriptStateV2.Completed, ScriptExitCodes.Canceled, [], 0)
                {
                    StopConfirmed = true,
                    KnownTicketStopConfirmed = true,
                    StartFenceEpoch = "epoch-b-1"
                };
            });

        var canceller = Canceller(new FakeV1Agent(_events), v2.Object);

        // Sweep 1: target A confirms stop while target B fails. Target A must be cleared immediately.
        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBeFalse();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slotA, scriptA.Ticket, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slotB, scriptB.Ticket, It.IsAny<CancellationToken>()), Times.Never);
        ledger.ShouldHaveSingleItem().Ticket.ShouldBe(scriptB.Ticket);

        // Target A restarts with a new epoch (would fail confirmation if still recorded), while target B recovers.
        agentARestarted = true;
        agentBReachable = true;

        (await canceller.TryCancelAllAndClearAsync(TaskId)).ShouldBeTrue();
        _store.Verify(s => s.ClearIfCurrentAsync(TaskId, slotB, scriptB.Ticket, It.IsAny<CancellationToken>()), Times.Once);
        ledger.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ScriptExitCodes.UnknownResult, false, false)]
    [InlineData(ScriptExitCodes.Canceled, false, false)]
    [InlineData(ScriptExitCodes.Canceled, true, false)]
    [InlineData(ScriptExitCodes.Canceled, true, true)]
    public async Task LegacyRecordWithoutEndpoint_RequiresProofOfAKnownTicket(int exitCode, bool confirmed, bool known)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "legacy-ticket", ScriptProtocolVersion.V1));
        Machines(1);
        var agent = new Mock<IAsyncScriptService>(MockBehavior.Strict);
        agent.Setup(a => a.CancelScriptAsync(It.Is<CancelScriptCommand>(c => c.Ticket.TaskId == "legacy-ticket")))
            .ReturnsAsync((CancelScriptCommand c) => new ScriptStatusResponse(c.Ticket, ProcessState.Complete, exitCode, [], 0)
            {
                StopConfirmed = confirmed,
                KnownTicketStopConfirmed = known
            });

        (await Canceller(agent.Object, new FakeV2Agent(_events)).TryCancelAllAsync(TaskId)).ShouldBe(confirmed && known);
        agent.Verify(a => a.CancelScriptAsync(It.IsAny<CancelScriptCommand>()), Times.Once);
    }

    // The recorded version wins over what the agent advertises now: a V2-recorded script is only addressable through V2.
    [Fact]
    public async Task ARecordWithoutAVersion_IsALegacyV1Script_AndNeverOpensAV2Client()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "legacy", ScriptProtocolVersion.V1));
        Machines(1);
        var factories = new FakeClientFactories(new FakeV1Agent(_events), new FakeV2Agent(_events));

        await Canceller(factories).CancelAllAsync(TaskId);

        _events.ShouldBe(["V1.Cancel:legacy"]);
        factories.V2Opened.ShouldBe(0);
    }

    [Fact]
    public async Task TwoScriptsOnOneMachine_AreBothCancelled()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "a", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(1, 11, 101), "b", ScriptProtocolVersion.V1));
        Machines(1);

        await Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId);

        _events.ShouldBe(["V1.Cancel:a", "V1.Cancel:b"], ignoreOrder: true);
    }

    // The machine provider shares the caller's one scoped DbContext, which allows a single operation at a time.
    [Fact]
    public async Task MachineLookups_NeverOverlap_AndEveryScriptIsStillCancelled()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "a", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(2, 10, 100), "b", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(3, 10, 100), "c", ScriptProtocolVersion.V1));
        var inFlight = 0;
        var overlapped = false;

        foreach (var id in new[] { 1, 2, 3 })
            _machines.Setup(m => m.GetMachinesByIdAsync(id, It.IsAny<CancellationToken>())).Returns(async () =>
            {
                if (Interlocked.Increment(ref inFlight) > 1) overlapped = true;

                await Task.Delay(50);
                Interlocked.Decrement(ref inFlight);

                return new Machine { Id = id, Name = $"agent-{id}", Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-cancel","Thumbprint":"AABBCCDD"}""" };
            });

        await Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId);

        overlapped.ShouldBeFalse("two lookups on one DbContext at once make EF throw, which would silently skip the cancel");
        _events.ShouldBe(["V1.Cancel:a", "V1.Cancel:b", "V1.Cancel:c"], ignoreOrder: true);
    }

    [Fact]
    public async Task AMachineLookupThatThrows_SkipsOnlyThatMachinesScripts()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "broken", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(2, 10, 100), "fine", ScriptProtocolVersion.V1));
        _machines.Setup(m => m.GetMachinesByIdAsync(1, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db blip"));
        Machines(2);

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId));

        _events.ShouldBe(["V1.Cancel:fine"]);
    }

    [Fact]
    public async Task NothingInFlight_TouchesNoAgent()
    {
        Recorded();
        var factories = new FakeClientFactories(new FakeV1Agent(_events), new FakeV2Agent(_events));

        await Canceller(factories).CancelAllAsync(TaskId);

        factories.V1Opened.ShouldBe(0);
        factories.V2Opened.ShouldBe(0);
    }

    // One unreachable agent must neither throw nor stop the reachable one from being cancelled.
    [Fact]
    public async Task AnUnreachableAgent_IsLogged_NotThrown_AndTheOthersAreStillCancelled()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "down", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(2, 10, 100), "up", ScriptProtocolVersion.V2));
        Machines(1, 2);
        var v2 = new FakeV2Agent(_events);

        await Should.NotThrowAsync(() => Canceller(new ThrowingV1Agent(), v2).CancelAllAsync(TaskId));

        _events.ShouldBe(["V2.Cancel:up"]);
    }

    // An agent that accepts the call and never answers must not hold the cancel past the retry budget plus the grace.
    [Fact]
    public async Task AHangingAgent_IsAbandonedWithinTheBound()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "hung", ScriptProtocolVersion.V1));
        Machines(1);
        var canceller = Canceller(new HangingV1Agent(), new FakeV2Agent(_events), cancelBudget: TimeSpan.FromMilliseconds(100), grace: TimeSpan.FromMilliseconds(200));
        var watch = Stopwatch.StartNew();

        await canceller.CancelAllAsync(TaskId);

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "the cancel must be bounded by CancelBudget + grace, not by the agent");
    }

    [Fact]
    public async Task AMachineThatNoLongerExists_IsSkipped_AndTheOthersAreCancelled()
    {
        Recorded(new InFlightScript(new DispatchSlot(9, 10, 100), "gone", ScriptProtocolVersion.V1), new InFlightScript(new DispatchSlot(1, 10, 100), "here", ScriptProtocolVersion.V1));
        Machines(1);

        await Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId);

        _events.ShouldBe(["V1.Cancel:here"]);
    }

    // The script lives in a dialect this server cannot speak: neither guess V1 nor throw.
    [Fact]
    public async Task AnUnrecognisedProtocol_IsNotCancelled_AndDoesNotThrow()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "future", null));
        Machines(1);

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId));

        _events.ShouldBeEmpty();
    }

    // ── Agent downgraded since the V2 ticket was recorded ───────────────────

    private static MachineRuntimeCapabilities V1OnlyAgent() => new() { SupportedServices = new[] { "IScriptService/v1" } };

    private static MachineRuntimeCapabilities V2Agent() => new() { SupportedServices = new[] { "IScriptService/v1", "IScriptService/v2" } };

    [Theory]
    [InlineData(typeof(ServiceNotFoundHalibutClientException))]
    [InlineData(typeof(MethodNotFoundHalibutClientException))]
    [InlineData(typeof(HalibutClientException))]
    public async Task AV2Cancel_ThatFails_WhenTheAgentWithdrewV2_IsRetriedOverV1(Type failure)
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent() };
        var v2 = new FakeV2Agent(_events) { CancelFailure = (Exception)Activator.CreateInstance(failure, "no such service") };

        await Canceller(new FakeV1Agent(_events), v2, refresher: refresher).CancelAllAsync(TaskId);

        _events.ShouldBe(["V2.Cancel:v2-ticket", "Caps.Refresh:1", "V1.Cancel:v2-ticket"]);
    }

    [Fact]
    public async Task AV2Cancel_ThatFails_WhileTheAgentStillAdvertisesV2_DoesNotFallBack()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V2Agent() };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new HalibutClientException("connection reset") };

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), v2, refresher: refresher).CancelAllAsync(TaskId));

        _events.ShouldNotContain("V1.Cancel:v2-ticket");
        refresher.RefreshCalls.ShouldBe(1);
    }

    [Fact]
    public async Task AV2Cancel_ThatFails_WhenTheAgentDoesNotAnswerCapabilities_DoesNotFallBack()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = null };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new HalibutClientException("unreachable") };

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), v2, refresher: refresher).CancelAllAsync(TaskId));

        _events.ShouldNotContain("V1.Cancel:v2-ticket");
    }

    [Fact]
    public async Task AV2Cancel_ThatFailsWithANonProtocolError_DoesNotAskTheAgentOrFallBack()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent() };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new InvalidOperationException("boom") };

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), v2, refresher: refresher).CancelAllAsync(TaskId));

        refresher.RefreshCalls.ShouldBe(0);
        _events.ShouldNotContain("V1.Cancel:v2-ticket");
    }

    [Fact]
    public async Task AV1Cancel_ThatFails_NeverAsksTheAgentForCapabilities()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v1-ticket", ScriptProtocolVersion.V1));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent() };

        await Should.NotThrowAsync(() => Canceller(new ThrowingV1Agent(), new FakeV2Agent(_events), refresher: refresher).CancelAllAsync(TaskId));

        refresher.RefreshCalls.ShouldBe(0);
    }

    [Fact]
    public async Task AFailingV2Cancel_WithoutARefresher_DoesNotFallBack()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var v2 = new FakeV2Agent(_events) { CancelFailure = new ServiceNotFoundHalibutClientException("no such service") };

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), v2).CancelAllAsync(TaskId));

        _events.ShouldBe(["V2.Cancel:v2-ticket"]);
    }

    // The whole cancel of one script (V2 attempt + capabilities refresh + V1 retry) shares ONE deadline of CancelBudget + grace: cancelling a paused task is an HTTP request.
    [Fact]
    public async Task AnUnreachableV2Agent_WhoseCapabilitiesCallHangs_IsAbandonedWithinTheOneBound()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent(), RefreshDelay = Timeout.InfiniteTimeSpan };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new HalibutClientException("unreachable") };
        var canceller = Canceller(new FakeV1Agent(_events), v2, cancelBudget: TimeSpan.FromMilliseconds(100), grace: TimeSpan.FromMilliseconds(200), refresher: refresher);

        await canceller.CancelAllAsync(TaskId).WaitAsync(TimeSpan.FromSeconds(10));

        _events.ShouldNotContain("V1.Cancel:v2-ticket");
    }

    [Fact]
    public async Task ADowngradeCancel_WhoseRefreshAndV1RetryAreSlow_StillEndsAtTheOriginalBound_NotASecondBudgetLater()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var budget = TimeSpan.FromSeconds(1.5);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent(), RefreshDelay = TimeSpan.FromSeconds(2.7) };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new ServiceNotFoundHalibutClientException("no such service") };
        var canceller = Canceller(new HangingV1Agent(), v2, cancelBudget: budget, grace: budget, refresher: refresher);
        var watch = Stopwatch.StartNew();

        await canceller.CancelAllAsync(TaskId).WaitAsync(TimeSpan.FromSeconds(15));

        _events.ShouldContain("Caps.Refresh:1");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3.6), "refresh (2.7s) + a second full 1.5s cancel budget would end at 4.2s; the one shared deadline ends it at 3.0s");
    }

    [Fact]
    public async Task ADowngradeCancel_WithinTheBound_StillCancelsOverV1()
    {
        Recorded(new InFlightScript(new DispatchSlot(1, 10, 100), "v2-ticket", ScriptProtocolVersion.V2));
        Machines(1);
        var refresher = new FakeCapabilitiesRefresher(_events) { AgentAnswer = V1OnlyAgent(), RefreshDelay = TimeSpan.FromMilliseconds(50) };
        var v2 = new FakeV2Agent(_events) { CancelFailure = new ServiceNotFoundHalibutClientException("no such service") };

        await Canceller(new FakeV1Agent(_events), v2, refresher: refresher).CancelAllAsync(TaskId).WaitAsync(TimeSpan.FromSeconds(10));

        _events.ShouldBe(["V2.Cancel:v2-ticket", "Caps.Refresh:1", "V1.Cancel:v2-ticket"]);
    }

    [Fact]
    public async Task AFailingStoreRead_DoesNotThrow()
    {
        _store.Setup(s => s.ListAsync(TaskId, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));

        await Should.NotThrowAsync(() => Canceller(new FakeV1Agent(_events), new FakeV2Agent(_events)).CancelAllAsync(TaskId));
    }

    private void Recorded(params InFlightScript[] scripts)
        => _store.Setup(s => s.ListAsync(TaskId, It.IsAny<CancellationToken>())).ReturnsAsync(scripts);

    private void Machines(params int[] ids)
    {
        foreach (var id in ids)
            _machines.Setup(m => m.GetMachinesByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new Machine { Id = id, Name = $"agent-{id}", Endpoint = """{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"sub-cancel","Thumbprint":"AABBCCDD"}""" });
    }

    private HalibutInFlightScriptCanceller Canceller(IAsyncScriptService v1, IAsyncScriptServiceV2 v2, TimeSpan? cancelBudget = null, TimeSpan? grace = null, IMachineCapabilitiesRefresher refresher = null)
        => Canceller(new FakeClientFactories(v1, v2), cancelBudget, grace, refresher);

    private HalibutInFlightScriptCanceller Canceller(FakeClientFactories factories, TimeSpan? cancelBudget = null, TimeSpan? grace = null, IMachineCapabilitiesRefresher refresher = null)
    {
        var selector = new ScriptDispatcherSelector(new IScriptDispatcher[] { new V1ScriptDispatcher(factories), new V2ScriptDispatcher(factories) });
        var budget = cancelBudget ?? TimeSpan.FromMilliseconds(200);

        return new HalibutInFlightScriptCanceller(_store.Object, _machines.Object, selector, new HalibutScriptObserver(), new RpcRetryHandler(budget, budget, budget), grace ?? TimeSpan.FromSeconds(1), refresher);
    }

    private sealed class ThrowingV1Agent : IAsyncScriptService
    {
        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command) => throw new NotSupportedException();

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request) => throw new NotSupportedException();

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command) => throw new HalibutClientException("agent unreachable");

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => throw new NotSupportedException();
    }

    private sealed class HangingV1Agent : IAsyncScriptService
    {
        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command) => throw new NotSupportedException();

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request) => throw new NotSupportedException();

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command) => new TaskCompletionSource<ScriptStatusResponse>().Task;

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => throw new NotSupportedException();
    }
}
