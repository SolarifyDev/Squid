using System.Linq;
using Squid.Core.Validators;
using Squid.Core.Validators.Account;
using Squid.Message.Enums.Account;
using Squid.Message.Requests.Account;

namespace Squid.UnitTests.Validators;

public class ListApiKeysRequestValidatorTests
{
    [Theory]
    [InlineData(14, null, null, true, null)]
    [InlineData(1, (int)ApiKeyState.Expiring, 5, true, null)]
    [InlineData(365, (int)ApiKeyState.Expired, null, true, null)]
    [InlineData(0, null, null, false, nameof(ListApiKeysRequest.ExpiringWithinDays))]
    [InlineData(366, null, null, false, nameof(ListApiKeysRequest.ExpiringWithinDays))]
    [InlineData(14, 99, null, false, nameof(ListApiKeysRequest.State))]
    [InlineData(14, null, 0, false, nameof(ListApiKeysRequest.UserId))]
    public void Validate(int expiringWithinDays, int? state, int? userId, bool expectedValid, string expectedProperty)
    {
        var request = new ListApiKeysRequest { ExpiringWithinDays = expiringWithinDays, State = (ApiKeyState?)state, UserId = userId };

        var result = new ListApiKeysRequestValidator().Validate(request);

        result.IsValid.ShouldBe(expectedValid);
        if (expectedProperty != null) result.Errors.Select(e => e.PropertyName).ShouldContain(expectedProperty);
    }

    [Fact]
    public void ThePagingOfEveryNewListIsValidatedToo()
    {
        new PagedRequestValidator().ForMessageType.IsAssignableFrom(typeof(ListApiKeysRequest)).ShouldBeTrue();
        new PagedRequestValidator().ForMessageType.IsAssignableFrom(typeof(ListUserApiKeysRequest)).ShouldBeTrue();
    }
}
