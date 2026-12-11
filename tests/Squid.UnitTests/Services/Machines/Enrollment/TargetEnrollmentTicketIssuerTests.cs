using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Enrollment.Installers;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Machines.Scripts.Tentacle;
using Squid.Core.Services.Server;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Settings.SelfCert;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Machines;
using Squid.Message.Models.Server;
using Microsoft.Extensions.Time.Testing;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Machines.Enrollment;

/// <summary>A ticket binds what the request names and who asked; its install commands come from the existing builders, with the ticket where the bootstrap key went.</summary>
public class TargetEnrollmentTicketIssuerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly TargetEnrollmentTicketCodec _codec = TargetEnrollmentTicketCodecTests.Codec("unit-test-jwt-key");
    private readonly Mock<IEventService> _events = new();
    private ServerConfigurationDto _server = new() { ServerUrl = "https://squid.example", CommsUrl = "https://squid.example:10943/" };

    [Fact]
    public async Task ATicket_BindsTheCallerSpaceKindEnvironmentsRolesAndName_ForTheLifetimeAsked()
    {
        var issued = await IssueAsync(Command(CommunicationStyle.TentaclePolling, roles: [" web ", "WEB", "db"], name: " web-1 ", expiresInMinutes: 45));
        var payload = _codec.ReadSigned(issued.Ticket);

        payload.ShouldSatisfyAllConditions(
            () => payload.UserId.ShouldBe(7),
            () => payload.ApiKeyId.ShouldBe(12),
            () => payload.Origin.ShouldBe(CallerOrigin.Mcp),
            () => payload.SpaceId.ShouldBe(1),
            () => payload.Kind.ShouldBe(CommunicationStyle.TentaclePolling),
            () => payload.EnvironmentIds.ShouldBe([4, 5]),
            () => payload.Roles.ShouldBe(["web", "db"]),
            () => payload.MachineName.ShouldBe("web-1"),
            () => payload.SubscriptionId.ShouldBeNull("a Tentacle makes its own"),
            () => payload.ExpiresAt.ShouldBe(Now.AddMinutes(45).ToUnixTimeSeconds()));
        issued.TicketId.ShouldBe(payload.Id);
        issued.ExpiresAt.ShouldBe(Now.AddMinutes(45));
    }

    [Fact]
    public async Task ATicket_LivesThirtyMinutes_WhenTheRequestSaysNothing() => (await IssueAsync(Command(CommunicationStyle.TentaclePolling))).ExpiresAt.ShouldBe(Now.AddMinutes(30));

    [Fact]
    public async Task EveryTentacleCommand_CarriesTheTicket_WhereTheBootstrapKeyWent()
    {
        var issued = await IssueAsync(Command(CommunicationStyle.TentaclePolling));

        issued.InstallCommands.Select(c => c.Id).ShouldBe(["linux-binary", "linux-docker-compose", "linux-docker-run", "windows-powershell"], ignoreOrder: true);
        issued.InstallCommands.ShouldAllBe(c => c.Content.Contains(issued.Ticket) && c.Content.Contains("Dev,Test"));
        issued.InstallCommands.Single(c => c.Id == "linux-binary").Content.ShouldContain($"--api-key \"{issued.Ticket}\"");
        issued.InstallCommands.Single(c => c.Id == "linux-binary").Content.ShouldContain("--comms-url \"https://squid.example:10943/\"");
    }

    [Fact]
    public async Task AKubernetesAgentTicket_BindsTheSubscriptionIdItsHelmCommandGives()
    {
        var issued = await IssueAsync(Command(CommunicationStyle.KubernetesAgent));
        var payload = _codec.ReadSigned(issued.Ticket);
        var helm = issued.InstallCommands.Single(c => c.Id == "kubernetes-agent-helm").Content;

        payload.SubscriptionId.ShouldMatch("^[0-9a-f]{32}$");
        helm.ShouldContain($"--set tentacle.subscriptionId=\"{payload.SubscriptionId}\"");
        helm.ShouldContain($"--set tentacle.apiKey=\"{issued.Ticket}\"");
        issued.InstallCommands.Select(c => c.Id).ShouldBe(["kubernetes-nfs-csi-driver", "kubernetes-agent-helm"]);
    }

    [Fact]
    public async Task AListeningTicket_BindsItsHost_AndNoOtherKindDoes()
    {
        _codec.ReadSigned((await IssueAsync(Command(CommunicationStyle.TentacleListening))).Ticket).ListeningHostName.ShouldBe("host.example");
        _codec.ReadSigned((await IssueAsync(Command(CommunicationStyle.TentaclePolling))).Ticket).ListeningHostName.ShouldBeNull();
    }

    [Fact]
    public async Task AnOperatingSystem_NarrowsTheTentacleCommands() => (await IssueAsync(Command(CommunicationStyle.TentacleListening, operatingSystem: "Windows"))).InstallCommands.ShouldAllBe(c => c.OperatingSystem == "Windows");

    [Fact]
    public async Task TheIssue_IsAuditedAsTheCaller_ByTicketIdOnly()
    {
        var issued = await IssueAsync(Command(CommunicationStyle.TentaclePolling));

        _events.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.TargetEnrollmentTicketIssued && r.SpaceId == 1 && ((TargetEnrollmentEventReferences)r.References).TicketId == issued.TicketId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnEnvironmentOfAnotherSpace_IsRefused() => await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => IssueAsync(Command(CommunicationStyle.TentaclePolling, environmentIds: [4, 9])));

    [Theory]
    [InlineData(CommunicationStyle.TentaclePolling, null, "https://squid.example:10943/", "serverUrl")]
    [InlineData(CommunicationStyle.KubernetesAgent, "https://squid.example", null, "serverCommsUrl")]
    public async Task AnAddressNeitherGivenNorConfigured_IsRefused(CommunicationStyle kind, string serverUrl, string commsUrl, string field)
    {
        _server = new ServerConfigurationDto { ServerUrl = serverUrl, CommsUrl = commsUrl };

        (await Should.ThrowAsync<TargetEnrollmentServerUrlMissingException>(() => IssueAsync(Command(kind)))).Field.ShouldBe(field);
    }

    [Fact]
    public async Task TheRequestsAddresses_WinOverTheConfiguredOnes_AndPlainHttpIsWarned()
    {
        var command = Command(CommunicationStyle.TentaclePolling);
        command.ServerUrl = "http://10.0.0.1:5000";
        command.ServerCommsUrl = "https://10.0.0.1:10943";

        var issued = await IssueAsync(command);

        issued.InstallCommands.Single(c => c.Id == "linux-binary").Content.ShouldContain("--server \"http://10.0.0.1:5000\"");
        issued.InstallCommands.Single(c => c.Id == "linux-binary").Content.ShouldContain("--comms-url \"https://10.0.0.1:10943\"");
        issued.Warning.ShouldBe(TargetEnrollmentTicketIssuer.PlainHttpWarning);
    }

    private Task<TargetEnrollmentTicketDto> IssueAsync(CreateTargetEnrollmentTicketCommand command)
    {
        var environments = new Mock<IEnvironmentDataProvider>();
        var server = new Mock<IServerConfigurationService>();
        var user = new Mock<ICurrentUser>();
        var provenance = new Mock<IRequestProvenanceAccessor>();

        environments.Setup(e => e.GetEnvironmentsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((List<int> ids, CancellationToken _) => Known.Where(e => ids.Contains(e.Id)).ToList());
        server.Setup(s => s.Get()).Returns(_server);
        user.Setup(u => u.Id).Returns(7);
        provenance.Setup(p => p.Current).Returns(new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 12, null) { Origin = CallerOrigin.Mcp });

        var scripts = new MachineScriptService(null, null, null, new SelfCertSetting(), [new LinuxBinaryScriptBuilder(), new LinuxDockerComposeScriptBuilder(), new LinuxDockerRunScriptBuilder(), new WindowsPowerShellScriptBuilder()], null, null);
        var installers = new ITargetEnrollmentInstaller[] { new TentacleEnrollmentInstaller(scripts), new KubernetesAgentEnrollmentInstaller(scripts) };

        return new TargetEnrollmentTicketIssuer(_codec, installers, environments.Object, server.Object, user.Object, provenance.Object, _events.Object, Mock.Of<IUnitOfWork>(), new FakeTimeProvider(Now)).IssueAsync(command, CancellationToken.None);
    }

    // Environment 9 is of space 2.
    private static readonly DeploymentEnvironment[] Known = [new() { Id = 4, Name = "Dev", SpaceId = 1 }, new() { Id = 5, Name = "Test", SpaceId = 1 }, new() { Id = 9, Name = "Other", SpaceId = 2 }];

    private static CreateTargetEnrollmentTicketCommand Command(CommunicationStyle kind, List<string> roles = null, string name = null, int? expiresInMinutes = null, List<int> environmentIds = null, string operatingSystem = null) => new()
    {
        SpaceId = 1,
        Kind = kind,
        EnvironmentIds = environmentIds ?? [4, 5],
        Roles = roles ?? ["web"],
        Name = name,
        ExpiresInMinutes = expiresInMinutes,
        OperatingSystem = operatingSystem,
        ListeningHostName = "host.example"
    };
}
