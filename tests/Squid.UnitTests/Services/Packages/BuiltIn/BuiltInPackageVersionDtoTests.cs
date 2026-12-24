using System.Text.Json;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

public class BuiltInPackageVersionDtoTests
{
    [Theory]
    [InlineData(false, false)]   // nothing hidden: the answer is the one callers had before the field existed
    [InlineData(true, true)]
    public void UseOutOfSight_IsInTheAnswerOnlyWhenThereIsSome(bool isUsedOutOfSight, bool expected)
    {
        var answer = JsonSerializer.Serialize(new BuiltInPackageVersionDto { IsUsedOutOfSight = isUsedOutOfSight }, JsonSerializerOptions.Web);

        answer.Contains("\"isUsedOutOfSight\":true").ShouldBe(expected);
        answer.Contains("isUsedOutOfSight").ShouldBe(expected);
    }
}
