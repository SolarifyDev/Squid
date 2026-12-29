using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>
/// The plans the Dockerfile and static-site recipes render, pinned as they were before recipes declared what they produce: the fingerprint decides whether a
/// published project's process is rebuilt, and the whole plan (inputs included) is what a preview shows. A change here rebuilds every published app's process.
/// </summary>
public class RecipePlanPinTests
{
    [Theory]
    [InlineData("dockerfile-expose", "c446220fddb03b0da229e1c26cb9d196ef8aa00d406ba38bf72beb5f39fba8af", "3b403dcca36f13271b1c4d812bacb5670b50b9e71bf06f1c263404b42d7e2a6e")]
    [InlineData("dockerfile-yaml", "fe8d12e158f03593183c5145ef0ad4266fc75818b36996f56de8c3408edd739a", "d939c251850e8625b7c395c7d7cc5bcac66c60fba08ed1166775b30fdcc9fe02")]
    [InlineData("static-root", "d8573111d67da651dc878dcfa2fdfc06523bc9a97c83de1bc68fee70d17c1f43", "1c473ebb9c1559e0453b5719ab9a8f107018237c7fbd9547c767137140b7753a")]
    [InlineData("static-dist", "1908e64b9f464855847add75efa198011ff20f5e82d8265e762686e3cd22a3a8", "8ba774f5d99c09ec9b261c351207a6250ae269d21283df1387bed9326b53b0c7")]
    public async Task TheRenderedPlan_IsByteIdentical(string fixture, string fingerprint, string planSha)
    {
        var plan = await RenderAsync(fixture);

        DeploymentPlanFingerprint.Of(plan).ShouldBe(fingerprint, "the process every published app was built with");
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(plan)))).ToLowerInvariant().ShouldBe(planSha, "the whole plan, inputs included");
    }

    private static Task<DeploymentPlan> RenderAsync(string fixture) => fixture switch
    {
        "dockerfile-expose" => new DockerfileRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"))), CancellationToken.None),
        "dockerfile-yaml" => new DockerfileRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Dockerfile(), RecipeFacts.Root("app"), (PackageFactKeys.SquidRunPort, "3000"), (PackageFactKeys.SquidHealthPath, "healthz"))), CancellationToken.None),
        "static-root" => new StaticSiteRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir("."))), CancellationToken.None),
        _ => new StaticSiteRecipe().RenderAsync(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Static(), RecipeFacts.StaticDir("dist"), RecipeFacts.Root("site"))), CancellationToken.None)
    };
}
