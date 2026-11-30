using System.Linq;
using Squid.Core.Services.Packages.BuiltIn.Retention;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>The pure rules: which version of a package is its highest, and which versions a retention run may delete.</summary>
public class BuiltInRetentionRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);

    private static BuiltInVersionRow Row(int id, string package, string version, int daysOld, bool inUse = false, long size = 100, bool fileRemoved = false)
    {
        return new BuiltInVersionRow { Id = id, PackageId = package, Version = version, PublishedDate = Now.AddDays(-daysOld), SizeBytes = size, InUse = inUse, FileRemoved = fileRemoved };
    }

    private static List<int> Expired(int days, params BuiltInVersionRow[] rows)
    {
        return BuiltInRetentionSelector.SelectExpired(rows, Now.AddDays(-days)).Select(r => r.Id).OrderBy(id => id).ToList();
    }

    // === highest version ===

    [Fact]
    public void HighestVersion_FollowsTheVersionOrder_NotThePublishDate()
    {
        var rows = new[] { Row(1, "A", "1.10.0", 30), Row(2, "A", "1.9.0", 1), Row(3, "A", "1.2.0", 10) };

        BuiltInVersionOrder.HighestVersion(rows).ShouldBe("1.10.0");
    }

    [Fact]
    public void HighestVersion_ARelease_BeatsItsOwnPreRelease()
    {
        var rows = new[] { Row(1, "A", "2.0.0-beta.1", 1), Row(2, "A", "2.0.0", 5) };

        BuiltInVersionOrder.HighestVersion(rows).ShouldBe("2.0.0");
    }

    [Fact]
    public void HighestVersion_AVersionThatDoesNotParse_RanksBelowEveryParseableOne_EvenWhenNewer()
    {
        var rows = new[] { Row(1, "A", "build-77", 0), Row(2, "A", "0.0.1", 90) };

        BuiltInVersionOrder.HighestVersion(rows).ShouldBe("0.0.1");
    }

    [Fact]
    public void HighestVersion_WhenNoneParses_TheNewestPublishedWins()
    {
        var rows = new[] { Row(1, "A", "alpha", 9), Row(2, "A", "beta", 2), Row(3, "A", "gamma", 5) };

        BuiltInVersionOrder.HighestVersion(rows).ShouldBe("beta");
    }

    [Fact]
    public void HighestVersion_OfNothing_IsNull()
    {
        BuiltInVersionOrder.HighestVersion([]).ShouldBeNull();
    }

    // === retention selection ===

    [Fact]
    public void SelectExpired_DeletesOldVersions_ButNeverTheHighestOfAPackage()
    {
        var expired = Expired(30, Row(1, "A", "1.0.0", 100), Row(2, "A", "2.0.0", 100), Row(3, "A", "3.0.0", 100));

        expired.ShouldBe([1, 2]);
    }

    [Fact]
    public void SelectExpired_KeepsTheHighestVersion_EvenWhenItIsTheOldestPublished()
    {
        var expired = Expired(30, Row(1, "A", "9.0.0", 400), Row(2, "A", "1.0.0", 200), Row(3, "A", "2.0.0", 100));

        expired.ShouldBe([2, 3]);
    }

    [Fact]
    public void SelectExpired_KeepsVersionsPublishedWithinTheWindow()
    {
        var expired = Expired(30, Row(1, "A", "1.0.0", 31), Row(2, "A", "2.0.0", 29), Row(3, "A", "3.0.0", 1));

        expired.ShouldBe([1]);
    }

    [Fact]
    public void SelectExpired_ExactlyOnTheCutoff_IsNotYetOldEnough()
    {
        var expired = Expired(30, Row(1, "A", "1.0.0", 30), Row(2, "A", "2.0.0", 1));

        expired.ShouldBeEmpty();
    }

    [Fact]
    public void SelectExpired_KeepsVersionsAReleaseSelects()
    {
        var expired = Expired(30, Row(1, "A", "1.0.0", 100, inUse: true), Row(2, "A", "2.0.0", 100), Row(3, "A", "3.0.0", 100));

        expired.ShouldBe([2]);
    }

    [Fact]
    public void SelectExpired_JudgesEachPackageOnItsOwn()
    {
        var expired = Expired(30, Row(1, "A", "1.0.0", 100), Row(2, "B", "1.0.0", 100), Row(3, "B", "2.0.0", 100));

        expired.ShouldBe([2]);
    }

    [Fact]
    public void SelectExpired_PackageIdsAreGroupedIgnoringCase()
    {
        var expired = Expired(30, Row(1, "Acme.Web", "1.0.0", 100), Row(2, "ACME.WEB", "2.0.0", 100));

        expired.ShouldBe([1]);
    }

    [Fact]
    public void SelectExpired_AnUnparseableVersion_IsNeverTheHighest_SoItCanExpireWhileAParseableOneStays()
    {
        var expired = Expired(30, Row(1, "A", "nightly", 100), Row(2, "A", "0.0.1", 100));

        expired.ShouldBe([1]);
    }

    [Fact]
    public void SelectExpired_ASinglePackageWithOneVersion_KeepsIt()
    {
        Expired(1, Row(1, "A", "1.0.0", 1000)).ShouldBeEmpty();
    }

    [Fact]
    public void SelectExpired_WhenTheHighestIsInUse_TheOthersAreStillJudgedOnTheirOwn()
    {
        var expired = Expired(30, Row(1, "A", "3.0.0", 100, inUse: true), Row(2, "A", "2.0.0", 100), Row(3, "A", "1.0.0", 100));

        expired.ShouldBe([2, 3]);
    }

    // An ephemeral version whose file was removed after its deployments can be the highest, but it can no longer be deployed (the version list leaves it out).
    // The newest version that still holds its file is then what keeps the package deployable, and it is kept too.
    [Fact]
    public void SelectExpired_WhenTheHighestHasNoFile_TheHighestStoredVersionIsKeptToo()
    {
        var expired = Expired(30, Row(1, "A", "3.0.0", 100, inUse: true, fileRemoved: true), Row(2, "A", "2.0.0", 100), Row(3, "A", "1.0.0", 100));

        expired.ShouldBe([3]);
    }

    [Fact]
    public void SelectExpired_WhenOnlyTheHighestHasAFile_NothingExtraIsKept()
    {
        var expired = Expired(30, Row(1, "A", "3.0.0", 100), Row(2, "A", "2.0.0", 100, fileRemoved: true), Row(3, "A", "1.0.0", 100));

        expired.ShouldBe([2, 3]);
    }
}
