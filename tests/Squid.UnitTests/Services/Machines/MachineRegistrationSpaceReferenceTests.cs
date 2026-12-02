using System.Linq;
using System.Text.Json;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Settings.SelfCert;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Machines;

/// <summary>
/// Registering an SSH, OpenClaw or Kubernetes API target by ids refuses environments, accounts and certificates that exist in another
/// space. Registration is called by scripts in the field, so an id that matches nothing is stored exactly as it always was.
/// </summary>
public class MachineRegistrationSpaceReferenceTests
{
    private const int Space = 1;
    private const int OwnId = 10;
    private const int ForeignId = 20;
    private const int SpacelessId = 30;
    private const int MissingId = 99;

    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly MachineRegistrationService _sut;
    private Machine _added;

    public MachineRegistrationSpaceReferenceTests()
    {
        var resources = new SpaceResourcesFake();

        foreach (var kind in new[] { ResourceKind.Environment, ResourceKind.DeploymentAccount, ResourceKind.Certificate })
            resources.Add(kind, OwnId, Space).Add(kind, ForeignId, 2).Add(kind, SpacelessId, null);

        _machines.Setup(p => p.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Machine, bool, CancellationToken>((m, _, _) => _added = m).Returns(Task.CompletedTask);

        _sut = new MachineRegistrationService(_machines.Object, new Mock<IMachinePolicyDataProvider>().Object, new Mock<IEnvironmentDataProvider>().Object, new Mock<IPollingTrustDistributor>().Object, new SelfCertSetting(), resources.Validator);
    }

    public enum Style { Ssh, OpenClaw, KubernetesApi }

    public enum Reference { Environment, Account, ClientCertificate, ClusterCertificate }

    private Task<RegisterMachineResponseData> RegisterAsync(Style style, Reference reference, params int[] ids)
    {
        var environmentIds = reference == Reference.Environment ? ids.ToList() : [OwnId];
        var references = reference == Reference.Environment ? [] : ids.Select(id => Ref(reference, id)).ToList();

        return style switch
        {
            Style.Ssh => _sut.RegisterSshAsync(new RegisterSshCommand { SpaceId = Space, MachineName = "ssh", Host = "h", EnvironmentIds = environmentIds, ResourceReferences = references }),
            Style.OpenClaw => _sut.RegisterOpenClawAsync(new RegisterOpenClawCommand { SpaceId = Space, MachineName = "claw", BaseUrl = "https://claw", EnvironmentIds = environmentIds, ResourceReferences = references }),
            _ => _sut.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { SpaceId = Space, MachineName = "kube", ClusterUrl = "https://kube", EnvironmentIds = environmentIds, ResourceReferences = references })
        };
    }

    private static EndpointResourceReference Ref(Reference reference, int id) => new()
    {
        Type = reference switch
        {
            Reference.Account => EndpointResourceType.AuthenticationAccount,
            Reference.ClientCertificate => EndpointResourceType.ClientCertificate,
            _ => EndpointResourceType.ClusterCertificate
        },
        ResourceId = id
    };

    public static TheoryData<Style, Reference> Cases()
    {
        var cases = new TheoryData<Style, Reference>();

        foreach (var style in Enum.GetValues<Style>())
        foreach (var reference in Enum.GetValues<Reference>())
            cases.Add(style, reference);

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Register_ReferencingAResourceOfAnotherSpace_IsRefused_AndAddsNothing(Style style, Reference reference)
    {
        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => RegisterAsync(style, reference, OwnId, ForeignId, MissingId));

        refused.Ids.ShouldBe([ForeignId]);
        refused.SpaceId.ShouldBe(Space);
        _machines.Verify(p => p.AddMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Field compatibility: an id that matches nothing was stored before this rule and still is; own-space and space-less ids too.
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Register_WithOwnSpaceSpacelessOrMissingIds_StoresThemAsBefore(Style style, Reference reference)
    {
        await RegisterAsync(style, reference, OwnId, SpacelessId, MissingId);

        _added.ShouldNotBeNull();

        if (reference == Reference.Environment) JsonSerializer.Deserialize<int[]>(_added.EnvironmentIds).ShouldBe([OwnId, SpacelessId, MissingId]);
        else _added.Endpoint.ShouldContain($"\"ResourceId\":{MissingId}");
    }
}
