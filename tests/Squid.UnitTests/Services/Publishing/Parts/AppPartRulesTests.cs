using System.Linq;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Parts;

/// <summary>Which lists of parts are an app. Every refusal has to say what to do instead.</summary>
public class AppPartRulesTests
{
    private static AppPart Api(string name = "api") => new() { Name = name, Public = true };

    private static AppPart Worker(string name = "worker") => new() { Name = name };

    private static string Refusal(params AppPart[] parts)
    {
        var refused = Should.Throw<RecipeInputInvalidException>(() => AppPartRules.Checked(parts));

        refused.Input.ShouldBe("parts");

        return refused.Reason;
    }

    [Fact]
    public void WhatIsRight_IsKept_TidiedUp()
    {
        var parts = AppPartRules.Checked([new AppPart { Name = "api", Dockerfile = "./api/Dockerfile", Folder = ".", Stage = " web ", Command = "", Port = 8080, Public = true, HealthPath = "healthz" }, new AppPart { Name = "worker", Command = " work --all ", Dockerfile = " " }]);

        parts.ShouldBe([new AppPart { Name = "api", Dockerfile = "api/Dockerfile", Folder = ".", Stage = "web", Port = 8080, Public = true, HealthPath = "/healthz" }, new AppPart { Name = "worker", Command = "work --all" }]);
    }

    // Kubernetes and an app that is an image will name something else, or nothing.
    [Fact]
    public void NeitherADockerfileNorAPort_IsAskedForHere() => AppPartRules.Checked([Api(), Worker()]).Count.ShouldBe(2);

    [Fact]
    public void TheNumberOfParts_IsTwoToTen()
    {
        var workers = Enumerable.Range(1, 10).Select(i => Worker($"worker-{i}")).ToArray();

        Refusal(Api()).ShouldContain("Give an empty list");
        AppPartRules.Checked([Api(), .. workers[..9]]).Count.ShouldBe(10);
        Refusal([Api(), .. workers]).ShouldContain("Upload the others as another app");
        Refusal(Api(), null).ShouldContain("Take it out");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Api")]
    [InlineData("api.worker")]
    [InlineData("-api")]
    [InlineData("api-")]
    [InlineData("api\n")]
    [InlineData("a234567890123456789012345678901")]
    public void AName_IsPartOfAContainersName(string name) => Refusal(Api(), Worker(name)).ShouldContain("Use lower case letters");

    [Fact]
    public void Names_AreUnique() => Refusal(Api(), Worker(), Worker()).ShouldContain("'worker'. Give each its own name");

    [Fact]
    public void ExactlyOnePart_IsPublic()
    {
        Refusal(Worker("one"), Worker("two")).ShouldContain("Make the part public that answers web requests");
        Refusal(Api("one"), Api("two")).ShouldContain("one and two are public");
    }

    [Theory]
    [InlineData("/etc/Dockerfile")]
    [InlineData("../Dockerfile")]
    [InlineData("https://example.com/Dockerfile")]
    [InlineData("$HOME/Dockerfile")]
    [InlineData("a\nb")]
    [InlineData("a\u202Eb")]
    public void Paths_StayInsideTheProject(string path)
    {
        Refusal(Api(), Worker() with { Dockerfile = path }).ShouldContain("'dockerfile' of the part 'worker' has to be a path inside the project");
        Refusal(Api(), Worker() with { Folder = path }).ShouldContain("'folder' of the part 'worker' has to be a path inside the project");
    }

    [Theory]
    [InlineData("--privileged")]
    [InlineData("a b")]
    [InlineData("a;b")]
    public void AStage_IsAName(string stage) => Refusal(Api(), Worker() with { Stage = stage }).ShouldContain("the name after AS");

    [Theory]
    [InlineData("work --password hunter2")]
    [InlineData("work\nmore")]
    [InlineData("work \u200B--all")]
    public void ACommand_HoldsNoSecret_AndOneLine(string command)
    {
        var refusal = Refusal(Api(), Worker() with { Command = command });

        refusal.ShouldContain("Give a secret as a variable");
        refusal.ShouldNotContain("hunter2");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void APort_IsAPort(int port) => Refusal(Api(), Worker() with { Port = port }).ShouldContain("not a port from 1 to 65535");

    [Theory]
    [InlineData("/a b")]
    [InlineData("/a\nb")]
    [InlineData("/a\u200Bb")]
    public void AHealthPath_IsAPath(string path) => Refusal(Api() with { HealthPath = path }, Worker()).ShouldContain("such as /healthz");
}
