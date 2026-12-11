using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Account;

/// <summary>Creates a key for the caller, or, with <see cref="Permission.UserEdit"/>, for a service account. Never for another person.</summary>
[SpaceLevelResource("API keys belong to a user account, which lives outside every space; no project, environment or project group scope applies")]
[RequiresPermission(Permission.UserEdit, UnlessSelf = true)]
[MessageSummary("Create an API key for yourself or for a service account.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateUserApiKeyCommand : ICommand, IUserScoped, IApiKeyLifetime
{
    /// <summary>The owner of the new key, taken from the route; null means the caller. Never read from the body.</summary>
    [JsonIgnore]
    public int? UserId { get; set; }

    /// <summary>What the key is for; shown in every key list.</summary>
    public string Purpose { get; set; }

    /// <summary>When the key stops working. Leave this and <see cref="ExpiresInDays"/> empty for a key that never expires; set at most one of them.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Days from now until the key stops working. Leave this and <see cref="ExpiresAt"/> empty for a key that never expires; set at most one of them.</summary>
    public int? ExpiresInDays { get; set; }

    /// <summary>Who the key is for: <see cref="ApiKeyKind.User"/> (the default when empty) or <see cref="ApiKeyKind.AiAgent"/>. Fixed once the key exists. A key created by an AI agent is always an AI-agent key, whatever is asked for here.</summary>
    public ApiKeyKind? Kind { get; set; }
}

public class CreateUserApiKeyResponse : SquidResponse<CreateUserApiKeyResponseData>
{
}

/// <summary>
/// The created key as every canonical key list shows it, plus the raw key: the only time it is ever returned. An AI agent never gets the raw key:
/// it gets <see cref="RevealUrl"/>, the page where the person who owns the agent's key views it once.
/// </summary>
public class CreateUserApiKeyResponseData : ApiKeySummaryDto
{
    [SecretField, RevealedToPerson(nameof(RevealUrl), Label = "API key")] public string ApiKey { get; set; }

    /// <summary>
    /// Only when an AI agent created the key: the page where its person views the raw key once (15 minutes by default). Hand it to them. Left
    /// out otherwise, so everyone else's answer keeps its shape.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string RevealUrl { get; set; }
}
