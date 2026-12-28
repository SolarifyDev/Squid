using System.Linq;
using Squid.Core.Services.Apps;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Apps;

public class AppPackageReferencesTests
{
    private const int Feed = 7;

    [Theory]
    [InlineData("#{Name}", "Acme.Web", true)]
    [InlineData("#{ name }", "acme.web", true)]
    [InlineData("Acme.#{Name}", "Web", true)]
    [InlineData("#{Name}.Web", "Acme", true)]
    [InlineData("#{Name}", "Acme", false)]
    [InlineData("Acme.#{Name}", "Web.Extra", false)]
    [InlineData("Acme.#{Name}", "", false)]
    [InlineData("AcmeX#{Name}", "Web", false)]
    [InlineData("#{Name}", ".*", false)]
    [InlineData("#{Name}", "#{Name}", false)]
    [InlineData("#{Name | ToLower}", "Acme.Web", false)]
    [InlineData("#{Another}", "Acme.Web", false)]
    [InlineData("#{if Name}Acme.Web#{/if}", "Acme.Web", false)]
    public void ATemplate_BecomesThePackage_OnlyByAKnownValue(string template, string value, bool expected)
    {
        var values = new[] { ("Name", "Something.Else"), ("Name", value) }.ToLookup(v => v.Item1, v => v.Item2, StringComparer.OrdinalIgnoreCase);

        AppPackageReferences.CanBecome(template, "Acme.Web", values).ShouldBe(expected);
    }

    [Fact]
    public void ManyVariablesWithManyValues_AreDecidedAtOnce()
    {
        var values = Enumerable.Range(0, 20).SelectMany(name => Enumerable.Range(0, 50).Select(_ => ($"V{name}", "a"))).ToLookup(v => v.Item1, v => v.Item2, StringComparer.OrdinalIgnoreCase);
        var template = string.Concat(Enumerable.Range(0, 20).Select(name => $"#{{V{name}}}"));

        AppPackageReferences.CanBecome(template, new string('a', 20), values).ShouldBeTrue();
        AppPackageReferences.CanBecome(template, new string('a', 20) + "b", values).ShouldBeFalse();
    }

    [Theory]
    [InlineData("7", " Acme.Web ", "Acme.Web")]
    [InlineData("8", "Acme.Web", null)]
    [InlineData("#{Feed}", "Acme.Web", null)]
    [InlineData(null, "Acme.Web", null)]
    [InlineData("7", " ", null)]
    [InlineData("7", null, null)]
    public void AStep_NamesItsPackage_WhenItTakesItFromTheFeed(string feedId, string packageId, string expected)
    {
        var properties = new[] { Property(SpecialVariables.Action.PackageFeedId, feedId), Property(SpecialVariables.Action.PackageId, packageId) };

        AppPackageReferences.Read(properties, Feed).Select(r => r.PackageId).ShouldBe(expected == null ? [] : [expected]);
    }

    // The feed of one step says nothing about the package of another.
    [Fact]
    public void AStep_IsReadByItself()
    {
        var properties = new[] { Property(SpecialVariables.Action.PackageFeedId, "7", actionId: 1), Property(SpecialVariables.Action.PackageId, "Acme.Web", actionId: 2) };

        AppPackageReferences.Read(properties, Feed).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""[{"PackageId":"Acme.Web","FeedId":7},{"PackageId":"Other","FeedId":"7"},{"PackageId":"Third","FeedId":8},{"PackageId":"","FeedId":7},{"FeedId":7},{"PackageId":"NoFeed"},3]""", new[] { "Acme.Web", "Other" })]
    [InlineData("""{"PackageId":"Acme.Web","FeedId":7}""", new string[0])]
    [InlineData("not json", new string[0])]
    [InlineData("", new string[0])]
    public void Containers_NameTheirImages_WhenTheyComeFromTheFeed(string containers, string[] expected)
    {
        AppPackageReferences.Read([Property(KubernetesProperties.Containers, containers)], Feed).Select(r => r.PackageId).ShouldBe(expected);
    }

    private static AppPackageProperty Property(string name, string value, int actionId = 1) => new(1, actionId, name, value);
}
