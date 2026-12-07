using System.Linq;
using Squid.Core.Validators.Machines;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Machines.Enrollment;

public class CreateTargetEnrollmentTicketCommandValidatorTests
{
    private readonly CreateTargetEnrollmentTicketCommandValidator _validator = new();

    [Theory]
    [InlineData(CommunicationStyle.TentaclePolling)]
    [InlineData(CommunicationStyle.TentacleListening)]
    [InlineData(CommunicationStyle.KubernetesAgent)]
    public void AnEnrollableKind_IsValid(CommunicationStyle kind) => _validator.Validate(Command(c => c.Kind = kind)).IsValid.ShouldBeTrue();

    [Theory]
    [InlineData("kind ssh", nameof(CreateTargetEnrollmentTicketCommand.Kind))]
    [InlineData("kind api", nameof(CreateTargetEnrollmentTicketCommand.Kind))]
    [InlineData("no space", nameof(CreateTargetEnrollmentTicketCommand.SpaceId))]
    [InlineData("no environment", nameof(CreateTargetEnrollmentTicketCommand.EnvironmentIds))]
    [InlineData("role with comma", "Roles[0]")]
    [InlineData("empty role", "Roles[0]")]
    [InlineData("zero minutes", nameof(CreateTargetEnrollmentTicketCommand.ExpiresInMinutes))]
    [InlineData("61 minutes", nameof(CreateTargetEnrollmentTicketCommand.ExpiresInMinutes))]
    [InlineData("port", nameof(CreateTargetEnrollmentTicketCommand.ListeningPort))]
    [InlineData("os", nameof(CreateTargetEnrollmentTicketCommand.OperatingSystem))]
    public void AnInvalidRequest_IsRefused_OnItsField(string change, string field)
    {
        var command = Command(c =>
        {
            switch (change)
            {
                case "kind ssh": c.Kind = CommunicationStyle.Ssh; break;
                case "kind api": c.Kind = CommunicationStyle.KubernetesApi; break;
                case "no space": c.SpaceId = 0; break;
                case "no environment": c.EnvironmentIds = []; break;
                case "role with comma": c.Roles = ["web,db"]; break;
                case "empty role": c.Roles = [""]; break;
                case "zero minutes": c.ExpiresInMinutes = 0; break;
                case "61 minutes": c.ExpiresInMinutes = 61; break;
                case "port": c.ListeningPort = 70000; break;
                case "os": c.OperatingSystem = "macOS"; break;
            }
        });

        _validator.Validate(command).Errors.Select(e => e.PropertyName).ShouldContain(field);
    }

    [Fact]
    public void SixtyMinutes_IsTheLongestLifetime() => _validator.Validate(Command(c => c.ExpiresInMinutes = 60)).IsValid.ShouldBeTrue();

    private static CreateTargetEnrollmentTicketCommand Command(Action<CreateTargetEnrollmentTicketCommand> change)
    {
        var command = new CreateTargetEnrollmentTicketCommand { SpaceId = 1, Kind = CommunicationStyle.TentaclePolling, EnvironmentIds = [4], Roles = ["web"] };

        change(command);

        return command;
    }
}
