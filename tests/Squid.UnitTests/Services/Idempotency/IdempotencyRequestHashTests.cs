using System.IO;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Idempotency;
using Squid.Core.Settings.Authentication;
using Squid.Message.Attributes;
using System.Linq;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Machine;

namespace Squid.UnitTests.Services.Idempotency;

public class IdempotencyRequestHashTests
{
    private readonly IdempotencyRequestHash _hash = Hash("unit-test-jwt-key");

    [Fact]
    public void KeyDerivationInfo_IsPinned()
    {
        // Changing it makes every stored hash mismatch: every retry in flight during the upgrade would be refused as a reused key.
        IdempotencyRequestHash.KeyInfo.ShouldBe("squid:idempotency-request-hash:v1");
    }

    [Fact]
    public void SameRequest_HashesTheSame_As64LowercaseHex()
    {
        var first = _hash.Of(new Sample { Name = "a", Secret = "s" });

        first.ShouldBe(_hash.Of(new Sample { Name = "a", Secret = "s" }));
        first.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Theory]
    [InlineData("b", "s", 1)]   // a plain field
    [InlineData("a", "t", 1)]   // a secret field
    [InlineData("a", "s", 2)]   // a [JsonIgnore] field, e.g. an id taken from the route
    public void AnyFieldThatDiffers_ChangesTheHash(string name, string secret, int routeId)
    {
        _hash.Of(new Sample { Name = name, Secret = secret, RouteId = routeId }).ShouldNotBe(_hash.Of(new Sample { Name = "a", Secret = "s", RouteId = 1 }));
    }

    [Fact]
    public void TheMessageType_IsPartOfTheHash()
    {
        _hash.Of(new Sample { Name = "a" }).ShouldNotBe(_hash.Of(new OtherSample { Name = "a" }));
    }

    [Fact]
    public void StreamsAreLeftOut_SoAnUploadHashesWithoutReadingIt()
    {
        using var first = new MemoryStream([1, 2, 3]);
        using var second = new MemoryStream([4, 5, 6]);

        _hash.Of(new Upload { Name = "a", Content = first }).ShouldBe(_hash.Of(new Upload { Name = "a", Content = second }));
        first.Position.ShouldBe(0);
    }

    [Fact]
    public void TheServerKey_IsPartOfTheHash()
    {
        _hash.Of(new Sample { Name = "a" }).ShouldNotBe(Hash("another-server-key").Of(new Sample { Name = "a" }));
    }

    [Fact]
    public void WithoutAJwtKey_HashingFailsLoudly()
    {
        Should.Throw<InvalidOperationException>(() => Hash(null).Of(new Sample()));
    }

    [Fact]
    public void Response_IsStoredWithoutItsSecretFields_AndReadsBackOtherwiseWhole()
    {
        var response = new CreateUserApiKeyResponse { Data = new CreateUserApiKeyResponseData { Id = 3, Purpose = "ci", ApiKey = "API-RAWSECRET" } };

        var json = IdempotencyJson.SerializeResponse(response);
        var replayed = (CreateUserApiKeyResponse)IdempotencyJson.DeserializeResponse(json, IdempotencyJson.ResolveType(IdempotencyJson.TypeName(response.GetType())));

        json.ShouldNotContain("API-RAWSECRET");
        replayed.Data.ApiKey.ShouldBeNull();
        replayed.Data.Id.ShouldBe(3);
        replayed.Data.Purpose.ShouldBe("ci");
    }

    [Fact]
    public void InstallScriptResponses_AreStoredWithoutTheScript_SoAReplayAnswersItNull()
    {
        var tentacle = new GenerateTentacleInstallScriptResponse { Data = new GenerateTentacleInstallScriptData { ServerThumbprint = "thumb", Scripts = [new TentacleInstallScript { Label = "Linux", Content = "install --api-key \"bootstrap-in-script\"" }] } };
        var agent = new GenerateKubernetesAgentInstallScriptResponse { Data = new GenerateKubernetesAgentInstallScriptData { SubscriptionId = "sub", AgentInstallScript = "helm --set tentacle.apiKey=\"bootstrap-in-script\"" } };

        var replayedTentacle = (GenerateTentacleInstallScriptResponse)Replay(tentacle);
        var replayedAgent = (GenerateKubernetesAgentInstallScriptResponse)Replay(agent);

        replayedTentacle.Data.Scripts.Single().Content.ShouldBeNull();
        replayedTentacle.Data.Scripts.Single().Label.ShouldBe("Linux");
        replayedTentacle.Data.ServerThumbprint.ShouldBe("thumb");
        replayedAgent.Data.AgentInstallScript.ShouldBeNull();
        replayedAgent.Data.SubscriptionId.ShouldBe("sub");
    }

    private static object Replay(object response)
    {
        var json = IdempotencyJson.SerializeResponse(response);

        json.ShouldNotContain("bootstrap-in-script");

        return IdempotencyJson.DeserializeResponse(json, IdempotencyJson.ResolveType(IdempotencyJson.TypeName(response.GetType())));
    }

    [Fact]
    public void NoResponse_StoresAndReplaysNothing()
    {
        IdempotencyJson.SerializeResponse(null).ShouldBeNull();
        IdempotencyJson.TypeName(null).ShouldBeNull();
        IdempotencyJson.DeserializeResponse(null, null).ShouldBeNull();
    }

    private static IdempotencyRequestHash Hash(string jwtKey) => new(new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build()));

    private sealed class Sample
    {
        public string Name { get; set; }

        [SecretField] public string Secret { get; set; }

        [JsonIgnore] public int RouteId { get; set; }
    }

    private sealed class OtherSample
    {
        public string Name { get; set; }
    }

    private sealed class Upload
    {
        public string Name { get; set; }

        [JsonIgnore] public Stream Content { get; set; }
    }
}
