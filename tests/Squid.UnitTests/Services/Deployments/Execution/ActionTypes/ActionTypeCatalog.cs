using System.Linq;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>Every descriptor and handler in Squid.Core, found by reflection so a new one cannot be forgotten by the guards.</summary>
internal static class ActionTypeCatalog
{
    internal static readonly IReadOnlyList<IActionTypeDescriptor> Descriptors = typeof(IActionTypeDescriptor).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IActionTypeDescriptor).IsAssignableFrom(t))
        .Select(t => (IActionTypeDescriptor)Activator.CreateInstance(t))
        .ToList();

    internal static readonly IActionTypeDescriptorRegistry Registry = new ActionTypeDescriptorRegistry(Descriptors);

    internal static IReadOnlyList<ActionTypeSpec> Specs => Registry.All;

    internal static IReadOnlyList<IActionHandler> Handlers() => typeof(IActionHandler).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IActionHandler).IsAssignableFrom(t))
        .Select(CreateWithNulls)
        .ToList();

    internal static ActionTypeSpec Spec(string actionType) => Registry.Find(actionType) ?? throw new InvalidOperationException($"No spec for {actionType}");

    internal static PropertySpec Property(string actionType, string key) => Spec(actionType).Properties.Single(p => p.Key == key);

    public static TheoryData<string> SpecTypes()
    {
        var data = new TheoryData<string>();

        foreach (var spec in Specs) data.Add(spec.Type);

        return data;
    }

    private static IActionHandler CreateWithNulls(Type handlerType)
    {
        var ctor = handlerType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var args = ctor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();

        return (IActionHandler)ctor.Invoke(args);
    }
}
