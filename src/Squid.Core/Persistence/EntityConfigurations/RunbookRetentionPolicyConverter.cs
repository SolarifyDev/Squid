using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.Core.Persistence.EntityConfigurations;

internal sealed class RunbookRetentionPolicyConverter() : ValueConverter<RunbookRunRetentionPolicy, string>(
    policy => JsonSerializer.Serialize(policy, (JsonSerializerOptions)null),
    json => JsonSerializer.Deserialize<RunbookRunRetentionPolicy>(json, (JsonSerializerOptions)null));
