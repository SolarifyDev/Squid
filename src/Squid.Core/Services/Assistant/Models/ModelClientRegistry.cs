using Squid.Core.Services.Assistant.Settings.Exceptions;

namespace Squid.Core.Services.Assistant.Models;

public sealed class ModelClientRegistry(IEnumerable<IModelClient> clients) : IModelClientRegistry
{
    public IReadOnlyList<IModelClient> All { get; } = clients.OrderBy(c => c.Kind, StringComparer.Ordinal).ToList();

    public IModelClient Resolve(string kind) => All.FirstOrDefault(c => c.Kind == kind) ?? throw new AssistantModelFormatNotFoundException(kind);
}
