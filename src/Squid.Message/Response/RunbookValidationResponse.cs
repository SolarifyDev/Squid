using System.Text.Json.Serialization;

namespace Squid.Message.Response;

public sealed class RunbookValidationResponse : SquidResponse
{
    [JsonPropertyName("validationCode")]
    public string ValidationCode { get; init; }

    [JsonPropertyName("validationField")]
    public string ValidationField { get; init; }
}
