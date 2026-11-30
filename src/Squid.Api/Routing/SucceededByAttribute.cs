namespace Squid.Api.Routing;

/// <summary>
/// Names the action whose canonical route succeeds this legacy-only action, for a legacy route whose request or response shape the canonical
/// route does not keep (e.g. an unpaged list). The successor is in the same controller unless <see cref="ControllerType"/> names another
/// one, which lets a legacy action of a controller that is not migrated point at a canonical route that lives elsewhere.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SucceededByAttribute : Attribute
{
    public SucceededByAttribute(string actionMethodName)
    {
        ActionMethodName = actionMethodName;
    }

    public SucceededByAttribute(Type controllerType, string actionMethodName)
    {
        ControllerType = controllerType;
        ActionMethodName = actionMethodName;
    }

    /// <summary>The controller declaring the successor; null for this action's own controller.</summary>
    public Type ControllerType { get; }

    public string ActionMethodName { get; }
}
