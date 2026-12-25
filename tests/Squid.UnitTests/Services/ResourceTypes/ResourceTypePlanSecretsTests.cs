using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.ResourceTypes;

/// <summary>
/// An account's credentials are secret field by field, as the account type catalog says for the type the body names (by number, as the API binds
/// it, or by name): a user name or key id is plain, so an agent writes it out and a marker there is refused; a password or secret key takes only a
/// marker. While the type is not named or not known, every text in the credentials stays secret (fail closed).
/// </summary>
public class ResourceTypePlanSecretsTests
{
    [Theory]
    [InlineData("1")]                    // UsernamePassword, as a number
    [InlineData("\"UsernamePassword\"")] // or by name
    public void APlainCredential_IsWrittenOut_ASecretOneIsRefused(string accountType)
    {
        var operation = Operation("""{"name":"a","accountType":TYPE,"credentials":{"username":"deploy","password":"hunter2"}}""".Replace("TYPE", accountType));

        PlanSecrets.LiteralSecretFields(operation, typeof(CreateDeploymentAccountCommand)).ShouldBe(["/body/credentials/password"]);
    }

    [Fact]
    public void AMarker_FitsOnlyASecretCredential()
    {
        var operation = Operation("""{"accountType":6,"credentials":{"accessKey":{"$secret":"new"},"secretKey":{"$secret":"new"}}}""");
        var sites = PlanSecrets.Find(operation);

        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/credentials/secretKey"), typeof(CreateDeploymentAccountCommand)).ShouldBeTrue();
        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/credentials/accessKey"), typeof(CreateDeploymentAccountCommand)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"credentials":{"username":"deploy","password":"p"}}""")]                       // no type named
    [InlineData("""{"accountType":0,"credentials":{"username":"deploy","password":"p"}}""")]       // None
    [InlineData("""{"accountType":4,"credentials":{"username":"deploy","password":"p"}}""")]       // a type without credentials
    [InlineData("""{"accountType":99,"credentials":{"username":"deploy","password":"p"}}""")]      // not an account type
    public void WhileTheTypeIsUnknown_EveryCredentialIsSecret(string body)
    {
        var operation = Operation(body);

        PlanSecrets.LiteralSecretFields(operation, typeof(UpdateDeploymentAccountCommand)).ShouldBe(["/body/credentials/username", "/body/credentials/password"]);
    }

    [Fact]
    public void AFieldTheTypeDoesNotHave_IsSecret_AndAnObjectInASecretField_IsWrittenOut()
    {
        var operation = Operation("""{"accountType":1,"credentials":{"username":"u","token":"t","password":{"nested":"n"}}}""");

        PlanSecrets.LiteralSecretFields(operation, typeof(CreateDeploymentAccountCommand)).ShouldBe(["/body/credentials/token", "/body/credentials/password"]);
    }

    [Fact]
    public void ATestOfUnsavedCredentials_IsShapedTheSameWay()
    {
        var operation = Operation("""{"accountType":5,"credentials":{"clientId":"c","tenantId":"t","subscriptionNumber":"s","key":"k"}}""");

        PlanSecrets.LiteralSecretFields(operation, typeof(TestDeploymentAccountCommand)).ShouldBe(["/body/credentials/key"]);
    }

    // A feed's properties are shaped but plain: nothing in them is a secret, and a marker there is refused.
    [Fact]
    public void AFeedsProperties_ArePlain()
    {
        var operation = Operation("""{"feedType":"NuGet Feed","properties":{"DownloadAttempts":{"$secret":"new"}},"password":{"$secret":"new"}}""");
        var sites = PlanSecrets.Find(operation);

        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/properties/DownloadAttempts"), typeof(CreateExternalFeedCommand)).ShouldBeFalse();
        PlanSecrets.IsSecretField(operation, sites.Single(s => s.Field == "/body/password"), typeof(CreateExternalFeedCommand)).ShouldBeTrue();
        PlanSecrets.LiteralSecretFields(Operation("""{"feedType":"NuGet Feed","username":"u","properties":{"DownloadAttempts":"3"}}"""), typeof(CreateExternalFeedCommand)).ShouldBeEmpty();
    }

    // In a secret field only a marker, nothing, or a read's mask carries no secret: a number, a flag, an object or a list was written out.
    [Theory]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":12345}}""", "/body/credentials/password")]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":true}}""", "/body/credentials/password")]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":["a"]}}""", "/body/credentials/password")]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":{"value":"p"}}}""", "/body/credentials/password")]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":""}}""", null)]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":null}}""", null)]
    [InlineData("""{"accountType":1,"credentials":{"username":"u","password":{"$secret":"new"}}}""", null)]
    [InlineData("""{"accountType":1,"credentials":"written-out"}""", "/body/credentials")]
    public void ANonTextLiteralInASecretField_IsWrittenOut(string body, string expected)
    {
        PlanSecrets.LiteralSecretFields(Operation(body), typeof(CreateDeploymentAccountCommand)).ShouldBe(expected == null ? [] : [expected]);
    }

    [Theory]
    [InlineData("""{"variables":[{"name":"a","value":42,"isSensitive":true}]}""", "/body/variables/0/value")]
    [InlineData("""{"variables":[{"name":"a","value":42,"isSensitive":false}]}""", null)]
    public void ANumberInATypedSecretField_IsWrittenOut(string body, string expected)
    {
        PlanSecrets.LiteralSecretFields(Operation(body), typeof(UpdateVariableSetCommand)).ShouldBe(expected == null ? [] : [expected]);
    }

    [Fact]
    public void AStoresSecretsMap_IsAMapOfSecrets_EachNonTextEntryWrittenOut()
    {
        var operation = Operation("""{"name":"s3","secrets":{"accessKey":7,"secretAccessKey":{"$secret":"new"},"kept":"********"}}""");

        PlanSecrets.LiteralSecretFields(operation, typeof(CreatePackageStoreCommand)).ShouldBe(["/body/secrets/accessKey"]);
    }

    private static PlanOperationDto Operation(string body) => new() { OperationId = "op", Body = JsonDocument.Parse(body).RootElement.Clone() };
}
