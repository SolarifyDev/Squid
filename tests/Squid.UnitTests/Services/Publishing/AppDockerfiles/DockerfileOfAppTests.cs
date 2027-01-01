using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.VariableSubstitution;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Publishing.AppDockerfiles;

/// <summary>The text as the step keeps it.</summary>
public class DockerfileOfAppTests
{
    // Every release made with it holds this name.
    [Fact]
    public void TheNameOfTheProperty_IsPinned() => SpecialVariables.Publishing.AppDockerfile.ShouldBe("Squid.Publish.Dockerfile");

    // A deployment puts variables into every property before a step runs, secrets as well.
    [Theory]
    [InlineData("FROM a\nLABEL v=\"#{Squid.Release.Number}\" n={{AppName}}\n")]
    [InlineData("# a comment #{Secret}\nFROM a\n\tRUN echo '\\u0023{Secret}' \"\\\\#{Secret}\"\n")]
    public void NoVariableIsPutIntoIt_AndItIsReadAsItWas(string text)
    {
        var variables = new VariableDictionary();
        variables.Set("Squid.Release.Number", "1.2.3");
        variables.Set("Secret", "hidden");

        var kept = DockerfileOfApp.Write(text);
        var deployed = VariableExpander.ExpandString(kept, variables);

        deployed.ShouldBe(kept);
        DockerfileOfApp.TryRead(deployed).ShouldBe(text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("FROM a")]
    [InlineData("{\"a\":1}")]
    public void WhatIsNoText_CountsAsNone(string property) => DockerfileOfApp.TryRead(property).ShouldBeNull();
}
