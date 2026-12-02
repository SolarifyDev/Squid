using System.Linq;
using System.Text.Json;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Machines;

/// <summary>
/// A machine edit may only add environments, accounts and certificates of the machine's own (stored) space; ids it already stores keep
/// saving, and its target tags (names) and machine policy (shared by every space) are not references of a space.
/// </summary>
public class MachineServiceSpaceReferenceTests
{
    private const int Space = 1;
    private const int OtherSpace = 2;
    private const int OwnId = 10;
    private const int ForeignId = 20;
    private const int SecondForeignId = 21;
    private const int SpacelessId = 30;
    private const int MissingId = 99;

    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly MachineService _sut;

    public MachineServiceSpaceReferenceTests()
    {
        var resources = new SpaceResourcesFake();

        foreach (var kind in new[] { ResourceKind.Environment, ResourceKind.DeploymentAccount, ResourceKind.Certificate })
            resources.Add(kind, OwnId, Space).Add(kind, ForeignId, OtherSpace).Add(kind, SecondForeignId, OtherSpace).Add(kind, SpacelessId, null);

        var mapper = new Mock<IMapper>();

        mapper.Setup(m => m.Map<MachineDto>(It.IsAny<Machine>())).Returns<Machine>(m => new MachineDto { Id = m.Id });

        _sut = new MachineService(mapper.Object, _machines.Object, new Mock<IPollingTrustDistributor>().Object, new InMemoryMachineRuntimeCapabilitiesCache(), resources.Validator);
    }

    public enum Reference { Environment, Account, ClientCertificate, ClusterCertificate }

    private Machine GivenSshMachine(int[] environmentIds = null, EndpointResourceReference[] references = null)
    {
        var machine = new Machine { Id = 7, Name = "ssh", SpaceId = Space, Roles = "[]", EnvironmentIds = JsonSerializer.Serialize(environmentIds ?? []), Endpoint = JsonSerializer.Serialize(new SshEndpointDto { CommunicationStyle = "Ssh", Host = "h", Port = 22, ResourceReferences = references?.ToList() }) };

        _machines.Setup(p => p.GetMachinesByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        return machine;
    }

    private static UpdateMachineCommand Edit(Reference reference, params int[] ids) => reference == Reference.Environment ? new UpdateMachineCommand { MachineId = 7, EnvironmentIds = ids.ToList() } : new UpdateMachineCommand { MachineId = 7, ResourceReferences = ids.Select(id => Ref(reference, id)).ToList() };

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

    private static ResourceKind KindOf(Reference reference) => reference switch
    {
        Reference.Environment => ResourceKind.Environment,
        Reference.Account => ResourceKind.DeploymentAccount,
        _ => ResourceKind.Certificate
    };

    private void ShouldNotHaveSaved() => _machines.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

    [Theory]
    [InlineData(Reference.Environment, ForeignId)]
    [InlineData(Reference.Environment, MissingId)]
    [InlineData(Reference.Account, ForeignId)]
    [InlineData(Reference.Account, MissingId)]
    [InlineData(Reference.ClientCertificate, ForeignId)]
    [InlineData(Reference.ClusterCertificate, MissingId)]
    public async Task Edit_AddingAReferenceOutsideTheMachineSpace_IsRefused_AndSavesNothing(Reference reference, int badId)
    {
        GivenSshMachine();

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => _sut.UpdateMachineAsync(Edit(reference, OwnId, badId), CancellationToken.None));

        refused.Kind.ShouldBe(KindOf(reference));
        refused.Ids.ShouldBe([badId]);
        refused.SpaceId.ShouldBe(Space);
        ShouldNotHaveSaved();
    }

    [Theory]
    [InlineData(Reference.Environment)]
    [InlineData(Reference.Account)]
    [InlineData(Reference.ClientCertificate)]
    public async Task Edit_WithReferencesOfTheOwnSpaceOrOfNoSpace_IsSaved(Reference reference)
    {
        GivenSshMachine();

        await _sut.UpdateMachineAsync(Edit(reference, OwnId, SpacelessId), CancellationToken.None);

        _machines.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // The command may name any space: the machine is checked against the space it is stored in.
    [Fact]
    public async Task Edit_IsCheckedAgainstTheStoredSpace_NotTheSpaceTheCommandNames()
    {
        GivenSshMachine();

        var edit = Edit(Reference.Environment, ForeignId);
        edit.SpaceId = OtherSpace;

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => _sut.UpdateMachineAsync(edit, CancellationToken.None));
        ShouldNotHaveSaved();
    }

    [Theory]
    [InlineData(Reference.Environment)]
    [InlineData(Reference.Account)]
    [InlineData(Reference.ClusterCertificate)]
    public async Task StoredMachineAlreadyReferencingAnotherSpace_KeepsSaving_ButCannotAddAnotherBadReference(Reference reference)
    {
        var stored = reference == Reference.Environment ? GivenSshMachine(environmentIds: [OwnId, ForeignId, MissingId]) : GivenSshMachine(references: [Ref(reference, OwnId), Ref(reference, ForeignId), Ref(reference, MissingId)]);

        await _sut.UpdateMachineAsync(Edit(reference, OwnId, ForeignId, MissingId), CancellationToken.None);
        await _sut.UpdateMachineAsync(new UpdateMachineCommand { MachineId = stored.Id, Name = "renamed" }, CancellationToken.None);

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => _sut.UpdateMachineAsync(Edit(reference, OwnId, ForeignId, SecondForeignId), CancellationToken.None));

        refused.Ids.ShouldBe([SecondForeignId]);
        _machines.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // Target tags are names matched in the machine's own space, and machine policies are shared by every space: neither is checked.
    [Fact]
    public async Task Edit_OfTargetTagsAndMachinePolicy_IsNotASpaceReference()
    {
        GivenSshMachine();

        await _sut.UpdateMachineAsync(new UpdateMachineCommand { MachineId = 7, Roles = ["any-tag"], MachinePolicyId = MissingId }, CancellationToken.None);

        _machines.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MachineOfNoSpace_IsNotChecked()
    {
        var machine = GivenSshMachine();
        machine.SpaceId = 0;

        await _sut.UpdateMachineAsync(Edit(Reference.Environment, ForeignId), CancellationToken.None);

        _machines.Verify(p => p.UpdateMachineAsync(It.IsAny<Machine>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
