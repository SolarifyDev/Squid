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
    [InlineData("dockerfile-expose", "6d0a6c88994d0efa4e2604701d0c36b757a6fa7b8516ff7785a684572763d833", "61856113c5c47f5f8e966ba490ec0e41a4bd53d3f94aed9c902633d73d3103d5")]
    [InlineData("dockerfile-yaml", "c73a077d2639d8268907a11bcc6d85b16bf00cbf902a16782c088b72cfb53ef6", "347051baf18d810230e8cef7203c3ae483e618d79c5260189828c0fccd1d6e48")]
    [InlineData("static-root", "598b9f26e3f67faeba04af6e2b01590c56f2767403ba9d1b6e616a7b9191e676", "484ca1d02e0dde852aa2cd55acfd3efe0471e24a90b3572ce4d57243e3dc486a")]
    [InlineData("static-dist", "3ed8d0806c03247ea9ca788fe666dff7d79e4e63098a3bdd5f93f9dff78dd8de", "dfcb2a91c70657a969e76cac766919e6eef822f37a93b74364b355c3c18aeac3")]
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
