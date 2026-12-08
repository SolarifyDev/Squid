using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

public interface IActionTypeDescriptorRegistry : ISingletonDependency
{
    IReadOnlyList<ActionTypeSpec> All { get; }

    ActionTypeSpec Find(string actionType);

    /// <summary>The spec <paramref name="alias"/> is another name of (<see cref="ActionTypeSpec.Aliases"/>); null when it names none.</summary>
    ActionTypeSpec FindByAlias(string alias);
}

public class ActionTypeDescriptorRegistry : IActionTypeDescriptorRegistry
{
    private readonly IReadOnlyDictionary<string, ActionTypeSpec> _specs;
    private readonly IReadOnlyDictionary<string, ActionTypeSpec> _aliases;

    public ActionTypeDescriptorRegistry(IEnumerable<IActionTypeDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        _specs = descriptors.Select(d => d.Spec).ToDictionary(s => s.Type, StringComparer.OrdinalIgnoreCase);
        _aliases = _specs.Values.SelectMany(s => (s.Aliases ?? []).Select(alias => (alias, s))).ToDictionary(a => a.alias, a => a.s, StringComparer.OrdinalIgnoreCase);
        All = _specs.Values.OrderBy(s => s.Type, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ActionTypeSpec> All { get; }

    public ActionTypeSpec Find(string actionType)
    {
        if (string.IsNullOrEmpty(actionType)) return null;

        return _specs.GetValueOrDefault(actionType);
    }

    public ActionTypeSpec FindByAlias(string alias)
    {
        if (string.IsNullOrEmpty(alias)) return null;

        return _aliases.GetValueOrDefault(alias);
    }
}
