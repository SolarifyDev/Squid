using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Persistence.EntityConfigurations;

internal sealed class RunbookRetentionPolicyConverter() : ValueConverter<RunbookRunRetentionPolicy, string>(
    policy => JsonSerializer.Serialize(policy, StorageOptions),
    json => JsonSerializer.Deserialize<RunbookRunRetentionPolicy>(json, StorageOptions))
{
    // Both Runbook and space policies store numeric modes in jsonb, independently of the API contract.
    private static readonly JsonSerializerOptions StorageOptions = new()
    {
        Converters = { new JsonNumberEnumConverter<RunbookRunRetentionMode>() }
    };
}
