using Squid.Core.Services.Packages.BuiltIn;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>The key a stored file is locked by: one formula, shared by the push side and the delete side.</summary>
public class BuiltInBlobLockTests
{
    [Fact]
    public void Key_IsTheStoreAndTheBlobKey_AndIsPinned()
    {
        BuiltInBlobLockKey.For(3, "ab/cd.zip").ShouldBe("3:ab/cd.zip");
    }

    [Fact]
    public void Key_OfDifferentStoresOrFiles_Differs_EvenWhenTheTextsRunTogether()
    {
        BuiltInBlobLockKey.For(1, "23:x").ShouldNotBe(BuiltInBlobLockKey.For(12, "3:x"));
        BuiltInBlobLockKey.For(1, "a").ShouldNotBe(BuiltInBlobLockKey.For(1, "b"));
        BuiltInBlobLockKey.For(1, "a").ShouldNotBe(BuiltInBlobLockKey.For(2, "a"));
    }

    [Fact]
    public void Key_IsCaseSensitive_BecauseBlobKeysAre()
    {
        BuiltInBlobLockKey.For(1, "A.zip").ShouldNotBe(BuiltInBlobLockKey.For(1, "a.zip"));
    }
}
