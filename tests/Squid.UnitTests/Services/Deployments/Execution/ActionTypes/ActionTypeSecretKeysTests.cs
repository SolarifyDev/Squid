using System.Linq;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Mapping.Actions;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Message.Constants;
using Squid.Message.Enums.OctopusImport;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The spec's Secret keys are the import's sensitive keys: the IIS and Windows Service mappers read them from the spec, so an imported
/// Octopus value for any of them is withheld. Types with secret keys but no import-side handling are pinned so the gap stays visible.
/// </summary>
public class ActionTypeSecretKeysTests
{
    [Fact]
    public void SecretKeys_ArePinned()
    {
        var secrets = ActionTypeCatalog.Specs.Where(s => s.SecretKeys().Count > 0).ToDictionary(s => s.Type, s => s.SecretKeys().OrderBy(k => k).ToList());

        secrets.Keys.OrderBy(t => t).ShouldBe([SpecialVariables.ActionTypes.DeployToIISWebSite, SpecialVariables.ActionTypes.DeployWindowsService, SpecialVariables.ActionTypes.KubernetesDeployContainers, SpecialVariables.ActionTypes.KubernetesDeploySecret]);
        secrets[SpecialVariables.ActionTypes.DeployToIISWebSite].ShouldBe(["Squid.Action.IISWebSite.ApplicationPoolPassword", "Squid.Action.IISWebSite.Certificate.PfxBase64", "Squid.Action.IISWebSite.Certificate.PfxPassword", "Squid.Action.IISWebSite.WebApplication.ApplicationPoolPassword"]);
        secrets[SpecialVariables.ActionTypes.DeployWindowsService].ShouldBe(["Squid.Action.WindowsService.CustomAccountPassword"]);
        secrets[SpecialVariables.ActionTypes.KubernetesDeployContainers].ShouldBe(["Squid.Action.KubernetesContainers.SecretValues"]);
        secrets[SpecialVariables.ActionTypes.KubernetesDeploySecret].ShouldBe(["Squid.Action.KubernetesContainers.SecretValues"]);
    }

    [Theory]
    [InlineData("Octopus.IIS", "Squid.Action.IISWebSite.WebSiteName")]
    [InlineData("Octopus.WindowsService", "Squid.Action.WindowsService.ServiceName")]
    [InlineData("Octopus.DeployWindowsService", "Squid.Action.WindowsService.ServiceName")]
    [InlineData("Octopus.WindowsServiceDeploy", "Squid.Action.WindowsService.ServiceName")]
    public void ImportMapper_WithholdsEverySpecSecretKey_AndKeepsAPlainOne(string octopusActionType, string plain)
    {
        var mapper = Mappers().Single(m => m.OctopusActionType == octopusActionType);
        var spec = ActionTypeCatalog.Spec(mapper.SquidActionType);
        var sourceKeys = spec.SecretKeys().Append(plain).ToDictionary(k => "Octopus." + k["Squid.".Length..], _ => "value");

        var result = mapper.Map(new OctopusDeploymentActionDto { Name = "Install", ActionType = octopusActionType, Properties = sourceKeys }, new OctopusImportActionMappingContext(new OctopusImportIdMap(), 7));

        result.Action.Properties.Select(p => p.PropertyName).ShouldBe([plain]);
        result.Diagnostics.ShouldContain(d => d.Code == OctopusImportActionMappingDiagnosticCodes.SensitiveActionPropertyValueOmitted);
    }

    // Known gap (spec A6): the Kubernetes import maps SecretValues as a plain property. Pinned so closing it is a deliberate change.
    [Fact]
    public void KubernetesSecretValues_AreNotYetTreatedAsSensitiveByTheImport()
    {
        var containers = Mappers().Single(m => m.SquidActionType == SpecialVariables.ActionTypes.KubernetesDeployContainers);
        var source = new Dictionary<string, string> { ["Octopus.Action.KubernetesContainers.SecretName"] = "app", ["Octopus.Action.KubernetesContainers.SecretValues"] = "{\"TOKEN\":\"value\"}" };

        var result = containers.Map(new OctopusDeploymentActionDto { Name = "Deploy", ActionType = containers.OctopusActionType, Properties = source }, new OctopusImportActionMappingContext(new OctopusImportIdMap(), 7));

        result.Action.Properties.ShouldContain(p => p.PropertyName == "Squid.Action.KubernetesContainers.SecretValues");
        Mappers().Any(m => m.SquidActionType == SpecialVariables.ActionTypes.KubernetesDeploySecret).ShouldBeFalse();
    }

    private static IReadOnlyList<IOctopusImportActionMapper> Mappers() => typeof(IOctopusImportActionMapper).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IOctopusImportActionMapper).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
        .Select(t => (IOctopusImportActionMapper)Activator.CreateInstance(t))
        .ToList();
}
