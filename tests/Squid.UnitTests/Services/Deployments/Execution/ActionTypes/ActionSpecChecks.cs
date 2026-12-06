using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Deployments.Process;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>The real spec validator over the real catalog, and the step-level check around it as an AI agent or as anyone else would meet it.</summary>
internal static class ActionSpecChecks
{
    internal static readonly IActionPropertiesValidator Validator = new ActionPropertiesValidator(ActionTypeCatalog.Registry);

    /// <summary>The check for a caller that is (or is not) an AI agent, whose messages are submitted unless <paramref name="submitted"/> says otherwise, over a step whose stored actions are <paramref name="stored"/>.</summary>
    internal static IDeploymentActionSpecCheck For(bool aiAgent, bool submitted = true, params (int Id, string Type, (string Key, string Value)[] Properties)[] stored)
    {
        var callContext = Mock.Of<IAgentCallContext>(c => c.IsSubmitted(It.IsAny<object>()) == submitted);
        var actions = new Mock<IDeploymentActionDataProvider>();
        var properties = new Mock<IDeploymentActionPropertyDataProvider>();

        actions.Setup(a => a.GetDeploymentActionsByStepIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored.Select(s => new DeploymentAction { Id = s.Id, ActionType = s.Type }).ToList());

        foreach (var action in stored)
            properties.Setup(p => p.GetDeploymentActionPropertiesByActionIdAsync(action.Id, It.IsAny<CancellationToken>())).ReturnsAsync(action.Properties.Select(p => new DeploymentActionProperty { ActionId = action.Id, PropertyName = p.Key, PropertyValue = p.Value }).ToList());

        return new DeploymentActionSpecCheck(Validator, Origin(aiAgent), callContext, actions.Object, properties.Object);
    }

    internal static ICallerOriginAccessor Origin(bool aiAgent) => Mock.Of<ICallerOriginAccessor>(o => o.IsAiAgent == aiAgent && o.Current == (aiAgent ? CallerOrigin.AiAgentKey : CallerOrigin.None));

    internal static List<ActionPropertyModel> Properties(params (string Key, string Value)[] properties) => properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList();
}
