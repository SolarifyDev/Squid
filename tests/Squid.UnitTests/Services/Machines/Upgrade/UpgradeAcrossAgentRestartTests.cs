using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Core.Settings.Halibut;
using Squid.Message.Commands.Machine;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>
/// An upgrade restarts the agent on purpose while the server watches its script: what the operator is told, with the real observer and the default patience (its probes run every second here instead of every five).
/// </summary>
public sealed class UpgradeAcrossAgentRestartTests
{
    private static readonly TimeSpan Away = TimeSpan.FromSeconds(5);

    private readonly HalibutScriptObserver _observer;
    private readonly RestartingAgent _agent = new();

    public UpgradeAcrossAgentRestartTests()
    {
        _observer = new HalibutScriptObserver(new ObserverSettings { InitialPollIntervalMs = 50, MaxPollIntervalMs = 100 }, new LivenessSettings { ProbeIntervalSeconds = 1, ProbeTimeoutSeconds = 1 }, _agent);
    }

    [Theory]
    [InlineData("Linux", MachineUpgradeStatus.Upgraded)]
    [InlineData("Windows", MachineUpgradeStatus.Initiated)]
    public async Task AnAgentThatIsBack_TellsTheOutcomeItself(string os, MachineUpgradeStatus expected)
    {
        _agent.ComesBack = true;

        (await UpgradeAsync(os)).Status.ShouldBe(expected);
    }

    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public async Task AnAgentThatNeverComesBack_LeavesTheUpgradeInitiated(string os)
    {
        (await UpgradeAsync(os)).Status.ShouldBe(MachineUpgradeStatus.Initiated);
    }

    private Task<MachineUpgradeOutcome> UpgradeAsync(string os)
    {
        var factory = new Mock<IHalibutClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<ServiceEndPoint>())).Returns(_agent);

        var machine = new Machine { Id = 7, Name = "restarting", Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub","Thumbprint":"AABB"}""" };
        IMachineUpgradeStrategy strategy = os == "Linux" ? new LinuxTentacleUpgradeStrategy(factory.Object, _observer) : new WindowsTentacleUpgradeStrategy(factory.Object, _observer);

        return strategy.UpgradeAsync(machine, "1.9.16", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>Goes away as soon as it is asked for the status; as with a polling agent, that question waits until it is back or Halibut gives up on it.</summary>
    private sealed class RestartingAgent : IAsyncScriptService, IAgentLivenessProbe
    {
        private int _asked;
        private volatile bool _away;

        public bool ComesBack { get; set; }

        public Task<bool> ProbeAsync(ServiceEndPoint endpoint, TimeSpan timeout, CancellationToken ct) => Task.FromResult(!_away);

        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command) => Task.FromResult(Answer(command.ScriptTicket, ProcessState.Running));

        public async Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request)
        {
            if (++_asked > 1) return Answer(request.Ticket, ProcessState.Complete);

            _away = true;
            await Task.Delay(Away);

            if (!ComesBack) throw new HalibutClientException("A request was sent to a polling endpoint, but the polling endpoint did not collect the request within the allowed time");

            _away = false;

            return Answer(request.Ticket, ProcessState.Running);
        }

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => Task.FromResult(Answer(command.Ticket, ProcessState.Complete));

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command) => Task.FromResult(new ScriptStatusResponse(command.Ticket, ProcessState.Complete, ScriptExitCodes.Canceled, [], 0));

        private static ScriptStatusResponse Answer(ScriptTicket ticket, ProcessState state) => new(ticket, state, 0, [], 0);
    }
}
