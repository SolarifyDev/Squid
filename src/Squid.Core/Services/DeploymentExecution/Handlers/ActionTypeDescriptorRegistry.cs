using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

public interface IActionTypeDescriptorRegistry : ISingletonDependency
{
    IReadOnlyList<ActionTypeSpec> All { get; }

    ActionTypeSpec Find(string actionType);
}

public class ActionTypeDescriptorRegistry : IActionTypeDescriptorRegistry
{
    private readonly IReadOnlyDictionary<string, ActionTypeSpec> _specs;

    public ActionTypeDescriptorRegistry(IEnumerable<IActionTypeDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        _specs = descriptors.Select(d => d.Spec).ToDictionary(s => s.Type, StringComparer.OrdinalIgnoreCase);
        All = _specs.Values.OrderBy(s => s.Type, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ActionTypeSpec> All { get; }

    public ActionTypeSpec Find(string actionType)
    {
        if (string.IsNullOrEmpty(actionType)) return null;

        return _specs.GetValueOrDefault(actionType);
    }
}
