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
    [InlineData("dockerfile-expose", "f6ca0a37d306a64fd285032980bb8dc8931843f81c769521965a98b254a5f221", "8d88a0749cfb7bd7abe066f9b6f475e7553d40650f5b0e9774f5a5671d329a6c")]
    [InlineData("dockerfile-yaml", "21b509b74a671b1467051dfd75814623c81288f54c3107b12fedea5d398a2a6e", "61389ab3be1db88cca1b11ea7d7ddafcd90d6ac040105bee12e2b8792b1b351a")]
    [InlineData("static-root", "0b23abb359bff1ff6eb83c521633c40ed999b4149e380fb933628be9a29c7887", "d76d6a36132197e52a6355e8bfbc6e81574e1d2bc8966a27f993802c45ab214b")]
    [InlineData("static-dist", "36b484a62e2c43fc921d7dee725dbc9a2c10606534bda16fcd1cb4ec61cff988", "a4dc8f1d632dcbaf10d4d4ac044e10b6b6259cee30d481e335c229996940550a")]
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
