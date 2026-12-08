using System.Text.Json;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Real Postgres, real DI: a machine of space 1 may only be put in environments, and reference accounts and certificates, of space 1. An
/// edit adding one of another space or one that does not exist is refused and writes nothing; a machine already stored with such a
/// reference keeps saving while the edit adds none. Registration by ids refuses only ids of another space: an id that matches nothing is
/// stored as it always was. A Tentacle re-registering by environment names keeps a machine whose stored environments are already mixed.
/// </summary>
public class IntegrationMachineSameSpaceReferences : IntegrationTestBase<IntegrationMachineSameSpaceReferences>
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;
    private const int Missing = 987654;

    public IntegrationMachineSameSpaceReferences() : base("MachineSameSpaceReferences", "squid_it_machine_same_space_references")
    {
    }

    private sealed record World(int OwnEnvironment, int ForeignEnvironment, int SecondForeignEnvironment, int OwnAccount, int ForeignAccount, int ForeignCertificate, string OwnEnvironmentName);

    private async Task<World> GivenWorldAsync()
    {
        var own = await AddEnvironmentAsync(SpaceId);

        return new World(own.Id, (await AddEnvironmentAsync(OtherSpaceId)).Id, (await AddEnvironmentAsync(OtherSpaceId)).Id, await AddAccountAsync(SpaceId), await AddAccountAsync(OtherSpaceId), await AddCertificateAsync(OtherSpaceId), own.Name);
    }

    private Task<Environment> AddEnvironmentAsync(int spaceId) => InsertAsync(new Environment { Name = $"env-{Guid.NewGuid():N}", Slug = $"env-{Guid.NewGuid():N}", SpaceId = spaceId });

    private async Task<int> AddAccountAsync(int spaceId) => (await InsertAsync(new DeploymentAccount { Name = $"acc-{Guid.NewGuid():N}", Slug = $"acc-{Guid.NewGuid():N}", SpaceId = spaceId, AccountType = AccountType.UsernamePassword, Credentials = """{"Username":"u","Password":"p"}""" })).Id;

    private async Task<int> AddCertificateAsync(int spaceId) => (await InsertAsync(new Certificate { Name = $"cert-{Guid.NewGuid():N}", SpaceId = spaceId, Thumbprint = Guid.NewGuid().ToString("N"), CertificateData = "data" })).Id;

    private async Task<T> InsertAsync<T>(T entity) where T : class, IEntity
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();
        });

        return entity;
    }

    private Task<int> SeedSshMachineAsync(int[] environmentIds, params int[] accountIds) => SeedMachineAsync(environmentIds, JsonSerializer.Serialize(new SshEndpointDto { CommunicationStyle = "Ssh", Host = "h", Port = 22, ResourceReferences = accountIds.Select(AccountRef).ToList() }));

    private async Task<int> SeedMachineAsync(int[] environmentIds, string endpoint)
    {
        var slug = $"machine-{Guid.NewGuid():N}";

        return (await InsertAsync(new Machine { Name = slug, Slug = slug, SpaceId = SpaceId, Roles = "[]", EnvironmentIds = JsonSerializer.Serialize(environmentIds), Endpoint = endpoint })).Id;
    }

    private static EndpointResourceReference AccountRef(int id) => new() { Type = EndpointResourceType.AuthenticationAccount, ResourceId = id };

    private Task<Machine> LoadAsync(int id) => Run<SquidDbContext, Machine>(db => db.Set<Machine>().AsNoTracking().SingleAsync(m => m.Id == id));

    private Task<Machine> LoadByNameAsync(string name) => Run<SquidDbContext, Machine>(db => db.Set<Machine>().AsNoTracking().SingleOrDefaultAsync(m => m.Name == name));

    private Task UpdateAsync(UpdateMachineCommand command) => Run<IMachineService>(service => service.UpdateMachineAsync(command, CancellationToken.None));

    private static int[] Ids(string json) => JsonSerializer.Deserialize<int[]>(json);

    private static int[] AccountIds(Machine machine) => JsonSerializer.Deserialize<SshEndpointDto>(machine.Endpoint).ResourceReferences.Select(r => r.ResourceId).ToArray();

    // ── Edit ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Edit_AddingAnEnvironmentAccountOrCertificateOutsideTheSpace_IsRefused_AndKeepsWhatIsStored()
    {
        var w = await GivenWorldAsync();
        var id = await SeedSshMachineAsync([w.OwnEnvironment], w.OwnAccount);

        var environment = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => UpdateAsync(new UpdateMachineCommand { MachineId = id, EnvironmentIds = [w.OwnEnvironment, w.ForeignEnvironment, Missing] }));
        var account = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => UpdateAsync(new UpdateMachineCommand { MachineId = id, ResourceReferences = [AccountRef(w.ForeignAccount)] }));
        var certificate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => UpdateAsync(new UpdateMachineCommand { MachineId = id, ResourceReferences = [new EndpointResourceReference { Type = EndpointResourceType.ClientCertificate, ResourceId = w.ForeignCertificate }] }));

        environment.Ids.ShouldBe(new[] { w.ForeignEnvironment, Missing }.Order());
        account.Kind.ShouldBe(ResourceKind.DeploymentAccount);
        account.Ids.ShouldBe([w.ForeignAccount]);
        certificate.Kind.ShouldBe(ResourceKind.Certificate);
        certificate.Ids.ShouldBe([w.ForeignCertificate]);

        var stored = await LoadAsync(id);

        Ids(stored.EnvironmentIds).ShouldBe([w.OwnEnvironment]);
        AccountIds(stored).ShouldBe([w.OwnAccount]);
    }

    [Fact]
    public async Task Edit_WithReferencesOfTheOwnSpace_IsSaved()
    {
        var w = await GivenWorldAsync();
        var id = await SeedSshMachineAsync([]);

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, EnvironmentIds = [w.OwnEnvironment], ResourceReferences = [AccountRef(w.OwnAccount)] });

        var stored = await LoadAsync(id);

        Ids(stored.EnvironmentIds).ShouldBe([w.OwnEnvironment]);
        AccountIds(stored).ShouldBe([w.OwnAccount]);
    }

    [Fact]
    public async Task StoredMachineAlreadyReferencingAnotherSpace_KeepsSaving_ButCannotAddAnotherBadReference()
    {
        var w = await GivenWorldAsync();
        var id = await SeedSshMachineAsync([w.OwnEnvironment, w.ForeignEnvironment], w.ForeignAccount);

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Name = $"renamed-{Guid.NewGuid():N}", IsDisabled = true });
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, EnvironmentIds = [w.OwnEnvironment, w.ForeignEnvironment], ResourceReferences = [AccountRef(w.ForeignAccount)] });

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => UpdateAsync(new UpdateMachineCommand { MachineId = id, EnvironmentIds = [w.OwnEnvironment, w.ForeignEnvironment, w.SecondForeignEnvironment] }));

        refused.Ids.ShouldBe([w.SecondForeignEnvironment]);
        Ids((await LoadAsync(id)).EnvironmentIds).ShouldBe([w.OwnEnvironment, w.ForeignEnvironment]);
    }

    // ── Registration by ids ──────────────────────────────────────────────────

    [Fact]
    public async Task RegisterSsh_ReferencingAnotherSpace_IsRefused_AndWritesNothing()
    {
        var w = await GivenWorldAsync();
        var byEnvironment = $"ssh-{Guid.NewGuid():N}"[..20];
        var byAccount = $"ssh-{Guid.NewGuid():N}"[..20];

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IMachineRegistrationService>(s => s.RegisterSshAsync(new RegisterSshCommand { SpaceId = SpaceId, MachineName = byEnvironment, Host = "h", EnvironmentIds = [w.OwnEnvironment, w.ForeignEnvironment], ResourceReferences = [AccountRef(w.OwnAccount)] })));
        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IMachineRegistrationService>(s => s.RegisterSshAsync(new RegisterSshCommand { SpaceId = SpaceId, MachineName = byAccount, Host = "h", EnvironmentIds = [w.OwnEnvironment], ResourceReferences = [AccountRef(w.ForeignAccount)] })));

        (await LoadByNameAsync(byEnvironment)).ShouldBeNull();
        (await LoadByNameAsync(byAccount)).ShouldBeNull();
    }

    [Fact]
    public async Task RegisterKubernetesApi_InAnEnvironmentOfAnotherSpace_IsRefused_AndWritesNothing()
    {
        var w = await GivenWorldAsync();
        var name = $"kube-{Guid.NewGuid():N}"[..20];

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IMachineRegistrationService>(s => s.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = name, ClusterUrl = "https://kube.example", UsePodServiceAccount = true, ResourceReferences = [], EnvironmentIds = [w.ForeignEnvironment] })));

        (await LoadByNameAsync(name)).ShouldBeNull();
    }

    // Field compatibility: an id that matches nothing is stored exactly as main stores it.
    [Fact]
    public async Task Register_WithOwnAndMissingIds_StoresThemAsBefore()
    {
        var w = await GivenWorldAsync();

        var ssh = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterSshAsync(new RegisterSshCommand { SpaceId = SpaceId, MachineName = $"ssh-{Guid.NewGuid():N}"[..20], Host = "h", EnvironmentIds = [w.OwnEnvironment, Missing], ResourceReferences = [AccountRef(Missing)] }));
        var openClaw = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterOpenClawAsync(new RegisterOpenClawCommand { SpaceId = SpaceId, MachineName = $"claw-{Guid.NewGuid():N}"[..20], BaseUrl = "https://claw", EnvironmentIds = [Missing] }));
        var kube = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = $"kube-{Guid.NewGuid():N}"[..20], ClusterUrl = "https://kube.example", UsePodServiceAccount = true, ResourceReferences = [], EnvironmentIds = [w.OwnEnvironment, Missing] }));

        var stored = await LoadAsync(ssh.MachineId);

        Ids(stored.EnvironmentIds).ShouldBe([w.OwnEnvironment, Missing]);
        AccountIds(stored).ShouldBe([Missing]);
        Ids((await LoadAsync(openClaw.MachineId)).EnvironmentIds).ShouldBe([Missing]);
        Ids((await LoadAsync(kube.MachineId)).EnvironmentIds).ShouldBe([w.OwnEnvironment, Missing]);
    }

    // ── Registration by names (Tentacle) ─────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TentacleReRegistration_OfAMachineWithMixedEnvironments_KeepsWorking(bool everyNameFound)
    {
        var w = await GivenWorldAsync();
        var subscription = $"sub-{Guid.NewGuid():N}";
        var id = await SeedMachineAsync([w.OwnEnvironment, w.ForeignEnvironment], JsonSerializer.Serialize(new TentaclePollingEndpointDto { CommunicationStyle = "TentaclePolling", SubscriptionId = subscription, Thumbprint = "AABBCC" }));
        var names = everyNameFound ? w.OwnEnvironmentName : $"{w.OwnEnvironmentName},Renamed-{Guid.NewGuid():N}";

        var response = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand { SpaceId = SpaceId, MachineName = "agent", Thumbprint = "AABBCC", SubscriptionId = subscription, Roles = "web", Environments = names, AgentVersion = "1.0.0" }));

        response.MachineId.ShouldBe(id);
        Ids((await LoadAsync(id)).EnvironmentIds).ShouldBe(everyNameFound ? [w.OwnEnvironment] : [w.OwnEnvironment, w.ForeignEnvironment]);
    }
}
