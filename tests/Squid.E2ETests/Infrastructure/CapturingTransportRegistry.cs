using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;

namespace Squid.E2ETests.Infrastructure;

/// <summary>
/// Wraps the real transport registry so each resolved transport runs its scripts through the capturing strategy while keeping its real variable contribution and
/// health checking: a deployment runs end to end in-process, and what each target would have received is recorded instead of sent.
/// </summary>
public sealed class CapturingTransportRegistry : ITransportRegistry
{
    private readonly Dictionary<CommunicationStyle, IDeploymentTransport> _transports;
    private readonly CapturingExecutionStrategy _capture;

    public CapturingTransportRegistry(IEnumerable<IDeploymentTransport> transports, CapturingExecutionStrategy capture)
    {
        _transports = transports.ToDictionary(t => t.CommunicationStyle);
        _capture = capture;
    }

    public IDeploymentTransport Resolve(CommunicationStyle style) => _transports.TryGetValue(style, out var t) ? new StrategyCapturingTransport(t, _capture) : null;

    private sealed class StrategyCapturingTransport : IDeploymentTransport
    {
        private readonly IDeploymentTransport _inner;

        public CommunicationStyle CommunicationStyle => _inner.CommunicationStyle;
        public IEndpointVariableContributor Variables => _inner.Variables;
        public IExecutionStrategy Strategy { get; }
        public IHealthCheckStrategy HealthChecker => _inner.HealthChecker;
        public ITransportCapabilities Capabilities => _inner.Capabilities;

        public StrategyCapturingTransport(IDeploymentTransport inner, IExecutionStrategy strategy)
        {
            _inner = inner;
            Strategy = strategy;
        }
    }
}
