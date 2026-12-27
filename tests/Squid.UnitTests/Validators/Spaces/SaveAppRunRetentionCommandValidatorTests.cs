using Squid.Core.Validators.Spaces;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Validators.Spaces;

public class SaveAppRunRetentionCommandValidatorTests
{
    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, null, true)]
    [InlineData(RunbookRunRetentionMode.Forever, null, true)]
    [InlineData(RunbookRunRetentionMode.Runs, 1, true)]
    [InlineData(RunbookRunRetentionMode.Days, int.MaxValue, true)]
    [InlineData(null, null, false)]
    [InlineData((RunbookRunRetentionMode)99, null, false)]
    [InlineData(RunbookRunRetentionMode.Default, 30, false)]
    [InlineData(RunbookRunRetentionMode.Forever, 1, false)]
    [InlineData(RunbookRunRetentionMode.Runs, null, false)]
    [InlineData(RunbookRunRetentionMode.Runs, 0, false)]
    [InlineData(RunbookRunRetentionMode.Days, null, false)]
    [InlineData(RunbookRunRetentionMode.Days, -1, false)]
    public void OnlyAModeWithTheNumberItNeeds_IsValid(RunbookRunRetentionMode? mode, int? quantity, bool valid)
    {
        new SaveAppRunRetentionCommandValidator().Validate(new SaveAppRunRetentionCommand { SpaceId = 1, Mode = mode, Quantity = quantity }).IsValid.ShouldBe(valid);
    }
}
