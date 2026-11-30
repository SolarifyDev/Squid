namespace Squid.Api.Routing;

/// <summary>Names the action whose canonical route succeeds this legacy-only action, for a legacy route whose request or response shape the canonical route does not keep (e.g. an unpaged list).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SucceededByAttribute(string actionMethodName) : Attribute
{
    public string ActionMethodName { get; } = actionMethodName;
}
