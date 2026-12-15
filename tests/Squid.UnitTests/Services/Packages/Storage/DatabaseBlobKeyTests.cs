using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Core.Services.Packages.Storage.Providers.Database;

namespace Squid.UnitTests.Services.Packages.Storage;

public sealed class DatabaseBlobKeyTests
{
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("/abs/key.zip")]
    [InlineData("a/../b.zip")]
    [InlineData("a/./b.zip")]
    [InlineData("a//b.zip")]
    [InlineData("a/b/")]
    [InlineData("a\\b.zip")]
    [InlineData("a\0b.zip")]
    [InlineData("a\nb.zip")]
    public void EnsureValid_RejectsKeysTheStoreCannotKeepSafely(string key)
    {
        Should.Throw<InvalidPackageBlobKeyException>(() => DatabaseBlobKey.EnsureValid(key));
    }

    [Fact]
    public void EnsureValid_RejectsAKeyLongerThanItsColumn()
    {
        var atLimit = new string('k', DatabaseBlobKey.MaxLength);

        Should.NotThrow(() => DatabaseBlobKey.EnsureValid(atLimit));
        Should.Throw<InvalidPackageBlobKeyException>(() => DatabaseBlobKey.EnsureValid(atLimit + "k"));
    }

    [Theory]
    [InlineData("acme/web/1.0.0.zip")]
    [InlineData("a")]
    [InlineData("sha256/ab/cd.tgz")]
    [InlineData("spaces and:colons are fine here.zip")]
    [InlineData(".squid-probe/0123")]
    public void EnsureValid_AcceptsOrdinaryKeys(string key)
    {
        Should.NotThrow(() => DatabaseBlobKey.EnsureValid(key));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("acme/")]
    [InlineData("acme/we")]
    public void EnsurePrefixValid_AcceptsEmptyAndPartialPrefixes(string prefix)
    {
        Should.NotThrow(() => DatabaseBlobKey.EnsurePrefixValid(prefix));
    }

    [Theory]
    [InlineData("a\\b")]
    [InlineData("a\0")]
    public void EnsurePrefixValid_RejectsBackslashAndControlCharacters(string prefix)
    {
        Should.Throw<InvalidPackageBlobKeyException>(() => DatabaseBlobKey.EnsurePrefixValid(prefix));
    }

    [Fact]
    public void IsProbe_FollowsTheProbePrefix()
    {
        DatabaseBlobKey.IsProbe($"{PackageBlobStoreProbe.KeyPrefix}abc").ShouldBeTrue();
        DatabaseBlobKey.IsProbe("acme/.squid-probe/abc").ShouldBeFalse();
    }
}
