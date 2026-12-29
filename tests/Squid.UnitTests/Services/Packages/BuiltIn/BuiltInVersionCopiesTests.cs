using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Retention;

namespace Squid.UnitTests.Services.Packages.BuiltIn;

public class BuiltInVersionCopiesTests
{
    [Theory]
    [InlineData("1.0.7", "1.0.7.1")]
    [InlineData("1.2", "1.2.0.1")]
    [InlineData("v1.2", "v1.2.0.1")]
    [InlineData("1.0.7.4", "1.0.7.5")]
    [InlineData("1.0.7.9223372036854775807", "1.0.7.9223372036854775807.1")]
    [InlineData("1.0.8-beta", "1.0.8-beta.1")]
    [InlineData("1.0.8-beta.1", "1.0.8-beta.1.1")]
    [InlineData("1.0.8.2-rc", "1.0.8.2-rc.1")]
    [InlineData("0.0.0-7fd1a60", "0.0.0-7fd1a60.1")]
    [InlineData("0.0.0-1234567", "0.0.0-1234567.1")]
    [InlineData("main", "main.1")]
    [InlineData("7", "7.1")]
    public void ItsForm_DecidesTheName(string version, string copy) => BuiltInVersionCopies.NextFree(version, false, [version]).ShouldBe(copy);

    [Theory]
    [InlineData("1.0.7.1", "1.0.7.2")]
    [InlineData("1.0.8-beta.1", "1.0.8-beta.2")]
    [InlineData("0.0.0-7fd1a60.3", "0.0.0-7fd1a60.4")]
    [InlineData("main.1", "main.2")]
    public void ACopyOfACopy_IsCountedOn(string version, string copy) => BuiltInVersionCopies.NextFree(version, true, [version]).ShouldBe(copy);

    [Theory]
    [InlineData("1.0.7", "1.0.7.1 1.0.7.2 1.0.7.4", "1.0.7.3")]
    [InlineData("1.0.7.1", "1.0.7.2", "1.0.7.3")]
    [InlineData("1.0.8-beta", "1.0.8-BETA.1", "1.0.8-beta.2")]
    [InlineData("main", "main.1", "main.2")]
    public void ANameThatIsTaken_IsLeftOut(string version, string taken, string copy) => BuiltInVersionCopies.NextFree(version, false, taken.Split(' ')).ShouldBe(copy);

    // The highest version is what a release takes, what retention keeps and what a new upload is compared with.
    [Theory]
    [InlineData("1.0.7", "1.0.8")]
    [InlineData("1.0.7", "1.0.8-alpha")]
    [InlineData("1.2", "1.2.1")]
    [InlineData("1.0.8-beta", "1.0.8")]
    [InlineData("1.0.8-beta", "1.0.8-rc")]
    [InlineData("1.0.8-beta.1", "1.0.8-beta.2")]
    [InlineData("0.0.0-7fd1a60", "0.0.0-8fd1a60")]
    [InlineData("0.0.0-7fd1a60", "0.0.0-7fd1a61")]
    public void ACopy_IsHigherThanItsVersion_AndLowerThanWhatComesNext(string version, string next)
    {
        var copy = BuiltInVersionCopies.NextFree(version, false, [version]);

        Highest(copy, version).ShouldBe(copy);
        Highest(copy, next).ShouldBe(next);
        Highest(BuiltInVersionCopies.NextFree(copy, true, [version, copy]), copy).ShouldNotBe(copy);
    }

    // No version can be told higher than such a name, and among them the newest is.
    [Fact]
    public void ACopyOfANameThatIsNoVersion_IsHighestOnlyAmongThose()
    {
        Highest("main.1", "main").ShouldBe("main.1");
        Highest("main.1", "0.0.1").ShouldBe("0.0.1");
    }

    // The first one is the newest, as a copy is.
    private static string Highest(params string[] versions) => BuiltInVersionOrder.HighestVersion(versions.Select((v, i) => new BuiltInVersionRow { Id = versions.Length - i, Version = v, PublishedDate = DateTimeOffset.UnixEpoch.AddDays(versions.Length - i) }));
}
