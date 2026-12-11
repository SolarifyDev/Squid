using System.Collections.Generic;
using System.Linq;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Events;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Core.Settings.SelfCert;
using Squid.Message.Models.Deployments.Machine;
using Squid.UnitTests.Services.Machines;

namespace Squid.UnitTests.Services.Deployments.OpenClaw;

/// <summary>Real MachineService + MachineRegistrationService over mocked data providers, sharing one real protector.</summary>
internal sealed class MachineServiceHarness
{
    private readonly Mock<IMachineDataProvider> _machines = new();
    private int _nextId = 100;

    public MachineServiceHarness(IAtRestSecretProtector protector, IDocumentChangeAnnotator annotator = null)
    {
        Protector = protector;

        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<MachineDto>(It.IsAny<Machine>())).Returns<Machine>(m => new MachineDto { Id = m.Id, Name = m.Name, Endpoint = m.Endpoint });
        mapper.Setup(m => m.Map<List<MachineDto>>(It.IsAny<List<Machine>>())).Returns<List<Machine>>(l => l.Select(m => new MachineDto { Id = m.Id, Name = m.Name, Endpoint = m.Endpoint }).ToList());

        Service = new MachineService(mapper.Object, _machines.Object, new Mock<IPollingTrustDistributor>().Object, new InMemoryMachineRuntimeCapabilitiesCache(), new SpaceResourcesFake().Validator, protector, annotator: annotator);

        _machines.Setup(x => x.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Machine, bool, CancellationToken>((m, _, _) => Added = m).Returns(Task.CompletedTask);

        Registration = new MachineRegistrationService(_machines.Object, new Mock<IMachinePolicyDataProvider>().Object, new Mock<IEnvironmentDataProvider>().Object, new Mock<IPollingTrustDistributor>().Object, new SelfCertSetting(), new SpaceResourcesFake().Validator, protector);
    }

    public Mock<IMachineDataProvider> Machines => _machines;
    public IAtRestSecretProtector Protector { get; }
    public MachineService Service { get; }
    public MachineRegistrationService Registration { get; }
    public Machine Added { get; private set; }

    public Machine SeedMachine(string endpointJson)
    {
        var machine = new Machine { Id = _nextId++, Name = $"m-{_nextId}", Endpoint = endpointJson, SpaceId = 1 };

        _machines.Setup(x => x.GetMachinesByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        return machine;
    }
}
