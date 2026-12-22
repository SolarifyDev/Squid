namespace Squid.Core.Services.Assistant.Models;

public interface IModelClientRegistry : IScopedDependency
{
    IReadOnlyList<IModelClient> All { get; }

    /// <summary>Throws <c>AssistantModelFormatNotFoundException</c> for a kind no client implements.</summary>
    IModelClient Resolve(string kind);
}
