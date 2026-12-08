using Squid.Core.Validators.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.UnitTests.Validators.Deployments;

public class WaitServerTaskProgressRequestValidatorTests
{
    [Theory]
    [InlineData(1, null, true)]
    [InlineData(25, 500, true)]
    [InlineData(20, 1, true)]
    [InlineData(0, null, false)]
    [InlineData(26, null, false)]
    [InlineData(20, 0, false)]
    [InlineData(20, 501, false)]
    public void WaitSecondsAndTake_AreBounded(int waitSeconds, int? take, bool valid)
    {
        var result = new WaitServerTaskProgressRequestValidator().Validate(new WaitServerTaskProgressRequest { TaskId = 1, WaitSeconds = waitSeconds, Take = take });

        result.IsValid.ShouldBe(valid);
    }
}
