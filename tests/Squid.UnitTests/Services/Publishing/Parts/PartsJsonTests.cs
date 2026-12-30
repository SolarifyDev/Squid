using System.Linq;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing.Parts;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Parts;

public class PartsJsonTests
{
    private static readonly AppPart Web = new() { Name = "web", Public = true, Port = 3000, HealthPath = "/ok" };

    [Fact]
    public void ThePropertyName_IsPinned() => PartsJson.Property.ShouldBe("Squid.Publish.Parts", "every stored release has it under this name");

    [Fact]
    public void AList_IsReadBackAsItWasWritten()
    {
        AppPart[] parts = [Web, new() { Name = "worker", Command = "say \"#{A}\" 'b' # ü \\", Dockerfile = "docker/Dockerfile", Folder = "app", Stage = "run" }];

        PartsJson.TryRead(PartsJson.Write(parts)).ShouldBe(parts);
    }

    // The deployment puts variables into the properties of every step before it runs.
    [Theory]
    [InlineData("work --key #{Secret}")]
    [InlineData("work ##{Secret} #{if Secret}#{Secret}#{/if}")]
    [InlineData("work #{if Secret")]
    public void ADeployment_NeverPutsAValueIntoTheList(string command)
    {
        AppPart[] parts = [Web, new() { Name = "worker", Command = command }];
        var variables = new VariableDictionary();
        variables.Set("Secret", "hunter2");

        var written = PartsJson.Write(parts);

        VariableExpander.ExpandString(written, variables).ShouldBe(written);
        PartsJson.TryRead(written).ShouldBe(parts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[")]
    [InlineData("[null]")]
    [InlineData("[{\"name\":\"web\",\"public\":true}]")]                                             // one part alone is no list
    [InlineData("[{\"name\":\"web\",\"public\":true},{\"name\":\"x'; id #\"}]")]
    public void WhatNobodyCouldHavePublished_CountsAsNoList(string property) => Release(property).ShouldBeNull();

    [Fact]
    public void WhatIsSwitchedOff_DoesNotCount()
    {
        var written = PartsJson.Write([]);

        Release(written).ShouldBeEmpty();
        Release(written, stepDisabled: true).ShouldBeNull();
        Release(written, actionDisabled: true).ShouldBeNull();
    }

    private static List<AppPart> Release(string property, bool stepDisabled = false, bool actionDisabled = false)
    {
        var action = new DeploymentActionSnapshotDataDto { IsDisabled = actionDisabled };
        if (property != null) action.Properties[PartsJson.Property] = property;

        return PartsOfRelease.Of(new() { StepSnapshots = [new DeploymentStepSnapshotDataDto { IsDisabled = stepDisabled, ActionSnapshots = [new(), action] }] });
    }
}
