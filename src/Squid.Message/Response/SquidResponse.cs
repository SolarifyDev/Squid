using System.Net;
using System.Text.Json.Serialization;

namespace Squid.Message.Response;

public class SquidResponse : IResponse
{
    public string Msg { get; set; }

    public HttpStatusCode Code { get; set; }

    /// <summary>
    /// When <see cref="Code"/> is <see cref="HttpStatusCode.Forbidden"/>, names the
    /// permission the user lacks (e.g. <c>"MachineCreate"</c>). Lets Tentacle CLI and
    /// install-script consumers programmatically detect "this is a permission issue,
    /// here's exactly which permission" without parsing <see cref="Msg"/>.
    /// Null on success / non-403 responses.
    /// </summary>
    [JsonPropertyName("missingPermission")]
    public string MissingPermission { get; set; }

    /// <summary>
    /// When <see cref="MissingPermission"/> is set, lists the built-in roles
    /// that grant it (e.g. <c>["Environment Manager", "Space Owner", "System Administrator"]</c>).
    /// Empty array when no built-in role grants the permission (operator must
    /// add it to a custom role). Null on success / non-403 responses.
    /// </summary>
    [JsonPropertyName("suggestedRoles")]
    public IReadOnlyList<string> SuggestedRoles { get; set; }

    /// <summary>
    /// Stable machine-readable code for structured validation failures.
    /// Null on success and unstructured failures.
    /// </summary>
    [JsonPropertyName("validationCode")]
    public string ValidationCode { get; set; }

    /// <summary>
    /// The request field associated with <see cref="ValidationCode"/>.
    /// </summary>
    [JsonPropertyName("validationField")]
    public string ValidationField { get; set; }

    /// <summary>
    /// Machine-readable kind of an Octopus import failure (e.g. <c>"Unreachable"</c>, <c>"Unauthorized"</c>,
    /// <c>"KeyRestricted"</c>, <c>"SessionNotFound"</c>), so the import page can tell a failure it can resume from one
    /// that needs a new key or a new session without parsing <see cref="Msg"/>. Null on success and on other failures.
    /// </summary>
    [JsonPropertyName("errorKind")]
    public string ErrorKind { get; set; }

    /// <summary>
    /// When <see cref="Code"/> is <see cref="HttpStatusCode.BadRequest"/> because the request failed validation, each
    /// problem with the field it is about (for example <c>ProviderConfig.ClusterName</c>), so a form can show it next to
    /// that field. Null otherwise.
    /// </summary>
    [JsonPropertyName("fieldErrors")]
    public IReadOnlyList<SquidFieldError> FieldErrors { get; set; }
}

public sealed record SquidFieldError(string Field, string Message);

public class SquidResponse<T> : SquidResponse
{
    public T Data { get; set; }
}
