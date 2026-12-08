using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// A step property's value is a secret field exactly where the action type catalog marks its key Secret (<c>[SecretWhenKey]</c>): a plan may
/// put a <c>{"$secret": …}</c> there and nowhere else in a step, an agent may not write a password out there (a <c>#{Variable}</c> reference
/// or what a read answered is fine), and the log, idempotency record and plan diff never show its value.
/// </summary>
public class SecretStepPropertyPlanTests
{
    private const string Pool = "Squid.Action.IISWebSite.ApplicationPoolPassword";
    private const string SiteName = "Squid.Action.IISWebSite.WebSiteName";

    [Theory]
    [InlineData(Pool, true)]
    [InlineData("squid.action.iiswebsite.applicationpoolpassword", true)]
    [InlineData("Squid.Action.KubernetesContainers.SecretValues", true)]
    [InlineData(SiteName, false)]
    public void IsSecretField_AStepPropertysValue_WhereTheCatalogMarksItsKeySecret(string key, bool expected)
    {
        var operation = Operation(StepBody(key, """{"$secret":"new","label":"pool password"}"""));

        PlanSecrets.IsSecretField(operation, PlanSecrets.Find(operation).Single(), typeof(CreateDeploymentStepCommand)).ShouldBe(expected);
        PlanSecrets.IsSecretField(operation, PlanSecrets.Find(operation).Single(), typeof(UpdateDeploymentStepCommand)).ShouldBe(expected);
    }

    [Fact]
    public void IsSecretField_NeverAStepPropertysName()
    {
        var operation = Operation("""{"step":{"actions":[{"properties":[{"propertyName":{"$secret":"new"},"propertyValue":"x"}]}]}}""");

        PlanSecrets.IsSecretField(operation, PlanSecrets.Find(operation).Single(), typeof(CreateDeploymentStepCommand)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(Pool, "hunter2", true)]
    [InlineData(Pool, "#{AppPoolPassword}", false)]
    [InlineData(Pool, "********", false)]
    [InlineData(Pool, "", false)]
    [InlineData("Squid.Action.KubernetesContainers.SecretValues", "{\\\"TOKEN\\\":\\\"t-1\\\"}", true)]
    [InlineData("Squid.Action.KubernetesContainers.SecretValues", "[{\\\"Key\\\":\\\"TOKEN\\\",\\\"Value\\\":\\\"********\\\"}]", false)]
    [InlineData("Squid.Action.KubernetesContainers.SecretValues", "{\\\"TOKEN\\\":\\\"#{Token}\\\"}", false)]
    [InlineData(SiteName, "hunter2", false)]
    public void LiteralSecretFields_APasswordWrittenOut_NotAReferenceOrWhatAReadAnswered(string key, string value, bool written)
    {
        var found = PlanSecrets.LiteralSecretFields(Operation(StepBody(key, $"\"{value}\"")), typeof(CreateDeploymentStepCommand));

        found.ShouldBe(written ? ["/body/step/actions/0/properties/0/propertyValue"] : []);
    }

    [Fact]
    public void Redact_TheCommand_AndItsAnswer_LeaveOutOnlyTheSecretValues()
    {
        var command = new CreateDeploymentStepCommand { ProcessId = 1, Step = new CreateOrUpdateDeploymentStepModel { Name = "IIS", Actions = [new CreateOrUpdateDeploymentActionModel { ActionType = "Squid.DeployToIISWebSite", Properties = [new ActionPropertyModel { PropertyName = Pool, PropertyValue = "pool-pw" }, new ActionPropertyModel { PropertyName = SiteName, PropertyValue = "Orders" }] }] } };
        var answer = new DeploymentStepDto { Name = "IIS", Actions = [new DeploymentActionDto { Properties = [new DeploymentActionPropertyDto { PropertyName = Pool, PropertyValue = "pool-pw" }, new DeploymentActionPropertyDto { PropertyName = SiteName, PropertyValue = "Orders" }] }] };

        foreach (var json in new[] { SecretJson.Redact(command, IdempotencyJson.ResponseOptions).ToJsonString(), SecretJson.Redact(answer, IdempotencyJson.ResponseOptions).ToJsonString() })
        {
            json.ShouldNotContain("pool-pw");
            json.ShouldContain("Orders");
            json.ShouldContain(Pool, Case.Insensitive, "the key itself is no secret");
        }
    }

    [Fact]
    public void Diff_NeverShowsASecretStepPropertysValue_OnEitherSide()
    {
        var current = new StepCurrent { Actions = [new DeploymentActionDto { Properties = [new DeploymentActionPropertyDto { PropertyName = Pool, PropertyValue = "stored-pw" }, new DeploymentActionPropertyDto { PropertyName = SiteName, PropertyValue = "Orders" }] }] };
        var request = new StepRequest { Actions = [new CreateOrUpdateDeploymentActionModel { Properties = [new ActionPropertyModel { PropertyName = Pool, PropertyValue = "new-pw" }, new ActionPropertyModel { PropertyName = SiteName, PropertyValue = "Invoices" }] }] };

        var diff = PlanDiff.Compute(current, request, [], deletes: false);
        var shown = JsonSerializer.Serialize(diff);

        diff.Changes.Select(c => c.Path).ShouldBe(["/actions"]);
        shown.ShouldNotContain("stored-pw");
        shown.ShouldNotContain("new-pw");
        shown.ShouldContain("Invoices");
    }

    private sealed class StepCurrent
    {
        public List<DeploymentActionDto> Actions { get; set; }
    }

    private sealed class StepRequest
    {
        public List<CreateOrUpdateDeploymentActionModel> Actions { get; set; }
    }

    private static string StepBody(string key, string valueJson) => $$$"""{"processId":1,"step":{"name":"IIS","actions":[{"actionType":"Squid.DeployToIISWebSite","properties":[{"propertyName":"{{{key}}}","propertyValue":{{{valueJson}}}}]}]}}""";

    private static PlanOperationDto Operation(string body) => new() { OperationId = "DeploymentStep_CreateDeploymentStep", Body = JsonDocument.Parse(body).RootElement.Clone() };
}
