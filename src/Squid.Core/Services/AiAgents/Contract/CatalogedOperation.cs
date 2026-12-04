using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>An operation of the agent catalog with what a search filters it on: the permissions its message needs, and whether only a person signed in interactively may send it.</summary>
public sealed record CatalogedOperation(AgentOperationDto Operation, IReadOnlyList<AgentPermissionDto> Permissions, bool InteractiveSessionOnly);
