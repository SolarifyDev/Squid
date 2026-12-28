using Squid.Core.Validators.Spaces;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Validators.Spaces;

public class UpdateSpaceCommandValidatorTests
{
    private readonly UpdateSpaceCommandValidator _validator = new();

    [Fact]
    public void Validate_NullRetentionPolicy_IsValid()
    {
        var result = _validator.Validate(new UpdateSpaceCommand
        {
            Id = 1,
            Name = "Default",
            DefaultRunbookRunRetentionPolicy = null
        });

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, null)]
    [InlineData(RunbookRunRetentionMode.Forever, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 1)]
    [InlineData(RunbookRunRetentionMode.Runs, 100)]
    [InlineData(RunbookRunRetentionMode.Days, 1)]
    [InlineData(RunbookRunRetentionMode.Days, 30)]
    public void Validate_ValidRetentionPolicy_IsValid(RunbookRunRetentionMode mode, int? quantity)
    {
        var result = _validator.Validate(new UpdateSpaceCommand
        {
            Id = 1,
            Name = "Default",
            DefaultRunbookRunRetentionPolicy = new RunbookRunRetentionPolicy(mode, quantity)
        });

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, 0)]
    [InlineData(RunbookRunRetentionMode.Default, 5)]
    [InlineData(RunbookRunRetentionMode.Forever, 0)]
    [InlineData(RunbookRunRetentionMode.Forever, 10)]
    [InlineData(RunbookRunRetentionMode.Runs, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 0)]
    [InlineData(RunbookRunRetentionMode.Runs, -1)]
    [InlineData(RunbookRunRetentionMode.Days, null)]
    [InlineData(RunbookRunRetentionMode.Days, 0)]
    [InlineData(RunbookRunRetentionMode.Days, -7)]
    [InlineData((RunbookRunRetentionMode)999, null)]
    [InlineData((RunbookRunRetentionMode)999, 5)]
    public void Validate_InvalidRetentionPolicy_IsInvalid(RunbookRunRetentionMode mode, int? quantity)
    {
        var result = _validator.Validate(new UpdateSpaceCommand
        {
            Id = 1,
            Name = "Default",
            DefaultRunbookRunRetentionPolicy = new RunbookRunRetentionPolicy(mode, quantity)
        });

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e =>
            e.PropertyName == nameof(UpdateSpaceCommand.DefaultRunbookRunRetentionPolicy)
            && e.ErrorMessage == "Choose the default policy, keep runs forever, or enter a positive number of runs or days.");
    }
}
