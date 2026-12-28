using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Apps that run out of memory. They run alone, because a server short of memory changes what the others see. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
[Collection(PublishCollections.Alone)]
public class PublishRecipeMemoryDockerE2ETests : PublishRecipeDockerTest
{
    [Theory]
    [InlineData("exit 4", null, PublishFailureCodes.RestartLoop)]
    [InlineData("exec tail /dev/zero", null, PublishFailureCodes.OutOfMemory)]
    [InlineData("exec tail /dev/zero", "true", PublishFailureCodes.OutOfMemory)]
    [InlineData("exec tail /dev/zero", "exit 1", PublishFailureCodes.RestartLoop)]          // no events: not allowed, or a Docker without them
    [InlineData("exec tail /dev/zero", "exec sleep 120", PublishFailureCodes.RestartLoop)]  // events that never come
    public async Task AVersionThatAnswersAndThenCrashes_IsRefused_WhileTheFirstOneKeepsServing(string crash, string beforeEvents, string code)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-one"))).ExitCode.ShouldBe(0);
        var started = app.StartedAt();

        var running = await app.StartAsync(new DockerfileRecipe(), PublishedApp.DockerfileApp("version-two", Shell(Serve + crash)), app.NewShim(s => (s.RunArguments, s.ForgetsMemory, s.BeforeEvents) = ("--memory 24m --memory-swap 24m", beforeEvents != null, beforeEvents)), "2.0.0");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ended = await running.WaitForExitAsync();

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(90), ended.Describe("events that never come must not hold up the deployment"));
        ended.ExitCode.ShouldNotBe(0, ended.Describe("it answers for two seconds and then crashes, again and again"));
        Outcome(ended).FailureCode.ShouldBe(code, ended.Describe("the reported reason"));
        ended.Output.ShouldContain("was left untouched");
        app.StartedAt().ShouldBe(started, "the running version was not even stopped");
        app.ContainersOf().ShouldBe([app.ContainerName]);
    }
}
