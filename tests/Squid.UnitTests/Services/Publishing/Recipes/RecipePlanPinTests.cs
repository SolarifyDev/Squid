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
    [InlineData("dockerfile-expose", "c446220fddb03b0da229e1c26cb9d196ef8aa00d406ba38bf72beb5f39fba8af", "9cd587398fd4a7e82579ca80927cd9f7d40aac8d89898cadf2b86c5c327d2c19")]
    [InlineData("dockerfile-yaml", "fe8d12e158f03593183c5145ef0ad4266fc75818b36996f56de8c3408edd739a", "3d06d9b433039649a5a3220864f2aa06f415cb7b3c4e993e51bbefdffebc0752")]
    [InlineData("static-root", "33b3f8b622ea3ae4a7dcd86dd63e02cd4dbde70a5ba41e65a0aabe5bc951b503", "0146b0af65490a6c4b13fe26aff77bbbf1883d36b9ef39a22b4691d55673fd85")]
    [InlineData("static-dist", "71457a35f4d95e00a9640c17b5fd944f6abe085837dbeedc9f3854078aaf092a", "e08d5d349fde8dd1223b52b9d587fec11fe6714ecb3497179c37bb7d680dee1b")]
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
