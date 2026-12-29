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
    [InlineData("dockerfile-expose", "0223d5d8df4565e1674af0f612522d322bc20f22ae97c38dcefac3859bffe0ed", "3d5e48deddafdba8aaa8d4bc1f9155efecb419b8071630eb8e6372b08a4a3822")]
    [InlineData("dockerfile-yaml", "1b146204f6c7f6c1377a17050e80f9bd6056d85a0e7b55b4499ec5145fdcf10c", "00a266b4ab3277433c7c10ca83899dcd9a75210f876358d6492fe8686cdde7df")]
    [InlineData("static-root", "2c6d06256cf4f40561c902b0cf64c6d4c92ba2f78a20a10ed3917b7cca9c0b7f", "021479fe98f8d50abac61b9d237371a982ea87fde5ea36414f20db4465b87a32")]
    [InlineData("static-dist", "e948760386b9cdfa2c897e196f15b3534aaafc976b384a1f4edc5323a51aa004", "229b94bbbfc192ad10471fc11690220c9568efc7c3e37128bf3fa182b4ce7ba6")]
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
