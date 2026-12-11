using System.Linq;
using System.Reflection;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Environments.Exceptions;
using Squid.Core.Services.Events;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Models.Events;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Deployments.Environments;

/// <summary>
/// An environment's protection changes only through UpdateEnvironmentProtectionCommand: a change is saved and recorded as one
/// EnvironmentProtectionChanged event with the old and new value, a repeat of the current value is a no-op, and no other write path
/// (the whole-environment update, the create, a DTO mapped back) can set or clear it.
/// </summary>
public class EnvironmentProtectionTests
{
    private const int SpaceId = 1;

    private readonly Mock<IEnvironmentDataProvider> _environments = new();
    private readonly Mock<IEventService> _events = new();
    private readonly IMapper _mapper = new MapperConfiguration(cfg => cfg.AddProfile<EnvironmentMapping>()).CreateMapper();
    private readonly EnvironmentService _service;

    public EnvironmentProtectionTests()
    {
        _service = new EnvironmentService(_mapper, _environments.Object, _events.Object);
    }

    [Theory]
    [InlineData(false, true, "false", "true")]
    [InlineData(true, false, "true", "false")]
    public async Task Change_IsSaved_AndRecordedAsOneEventWithTheOldAndNewValue(bool before, bool after, string oldValue, string newValue)
    {
        var environment = Existing(before);
        RecordEventRequest recorded = null;
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>((r, _) => recorded = r).Returns(Task.CompletedTask);

        var dto = await _service.UpdateEnvironmentProtectionAsync(Command(environment.Id, after), CancellationToken.None);

        dto.IsProtected.ShouldBe(after);
        _environments.Verify(p => p.UpdateEnvironmentAsync(It.Is<DeploymentEnvironment>(e => e.Id == environment.Id && e.IsProtected == after), true, It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        recorded.Category.ShouldBe(EventCategory.EnvironmentProtectionChanged);
        recorded.SpaceId.ShouldBe(SpaceId);
        recorded.EnvironmentId.ShouldBe(environment.Id);
        recorded.DocumentId.ShouldBe(environment.Id);

        var references = recorded.References.ShouldBeOfType<DocumentEventReferences>();
        references.DocumentType.ShouldBe("Environment");
        references.Name.ShouldBe(environment.Name);
        references.Changes.ShouldHaveSingleItem().ShouldBe(new DocumentFieldChange { Field = "IsProtected", OldValue = oldValue, NewValue = newValue });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatOfTheCurrentValue_ChangesAndRecordsNothing(bool value)
    {
        var environment = Existing(value);

        var dto = await _service.UpdateEnvironmentProtectionAsync(Command(environment.Id, value), CancellationToken.None);

        dto.IsProtected.ShouldBe(value);
        _environments.Verify(p => p.UpdateEnvironmentAsync(It.IsAny<DeploymentEnvironment>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnvironmentOutsideTheRequestSpace_IsNotFound()
    {
        var environment = Existing(false);

        var command = new UpdateEnvironmentProtectionCommand { Id = environment.Id, SpaceId = SpaceId + 1, IsProtected = true };

        await Should.ThrowAsync<EnvironmentNotFoundException>(() => _service.UpdateEnvironmentProtectionAsync(command, CancellationToken.None));
        environment.IsProtected.ShouldBeFalse();
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void WholeEnvironmentUpdate_KeepsProtection()
    {
        var environment = Existing(true);

        _mapper.Map(new UpdateEnvironmentCommand { Id = environment.Id, SpaceId = SpaceId, Name = "renamed", Slug = "renamed" }, environment);

        environment.IsProtected.ShouldBeTrue();
        environment.Name.ShouldBe("renamed");
    }

    [Fact]
    public void DtoMappedBack_KeepsProtection()
    {
        var environment = Existing(true);

        _mapper.Map(new EnvironmentDto { Id = environment.Id, SpaceId = SpaceId, Name = "renamed", IsProtected = false }, environment);

        environment.IsProtected.ShouldBeTrue();
    }

    [Fact]
    public void NewEnvironment_IsUnprotected()
    {
        _mapper.Map<DeploymentEnvironment>(new CreateEnvironmentCommand { SpaceId = SpaceId, Name = "new", Slug = "new" }).IsProtected.ShouldBeFalse();
    }

    [Theory]
    [InlineData(typeof(CreateEnvironmentCommand))]
    [InlineData(typeof(UpdateEnvironmentCommand))]
    public void OtherEnvironmentWrites_CannotCarryProtection(Type command)
    {
        command.GetProperty(nameof(EnvironmentDto.IsProtected)).ShouldBeNull($"{command.Name} must not carry IsProtected: only UpdateEnvironmentProtectionCommand changes it");
    }

    [Fact]
    public void Command_IsAHighRiskEnvironmentEdit_ScopedToTheEnvironment()
    {
        var type = typeof(UpdateEnvironmentProtectionCommand);

        type.GetCustomAttribute<RequiresPermissionAttribute>()!.Permission.ShouldBe(Permission.EnvironmentEdit);
        type.GetCustomAttribute<ChangeRiskAttribute>()!.Risk.ShouldBe(ChangeRisk.High);
        type.GetProperty(nameof(UpdateEnvironmentProtectionCommand.Id))!.GetCustomAttribute<ResourceScopeAttribute>()!.Kind.ShouldBe(ResourceKind.Environment);
    }

    private DeploymentEnvironment Existing(bool isProtected)
    {
        var environment = new DeploymentEnvironment { Id = 7, SpaceId = SpaceId, Name = "Production", Slug = "production", IsProtected = isProtected };

        _environments.Setup(p => p.GetEnvironmentByIdInSpaceAsync(environment.Id, SpaceId, It.IsAny<CancellationToken>())).ReturnsAsync(environment);

        return environment;
    }

    private static UpdateEnvironmentProtectionCommand Command(int id, bool isProtected) => new() { Id = id, SpaceId = SpaceId, IsProtected = isProtected };
}
