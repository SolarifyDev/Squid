using Squid.Core.Services.Assistant.Models;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

public interface IAssistantModelConnectionTester : IScopedDependency
{
    /// <summary>
    /// Runs the checks against one connection and reports each in words. Never throws for a failed call: the failure is the check's result. The reasons
    /// carry the HTTP status and a fixed explanation only, never the key or anything the provider answered.
    /// </summary>
    Task<AssistantModelConnectionTestResult> TestAsync(IModelClient client, ModelConnection connection, CancellationToken ct);
}
