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

/// <summary>
/// Something the server accepted but would refuse from an AI agent (an unknown property key, a value its reader does not recognise): the
/// field it is about, the property key when there is one, and what is wrong.
/// </summary>
public sealed record SquidWarning(string Field, string Key, string Message);

/// <summary>
/// A response that reports <see cref="SquidWarning"/>s next to its data. Null when there are none, and then left out of the JSON; a legacy
/// route never carries them, so its answers stay exactly what they were.
/// </summary>
public interface IHasWarnings
{
    IReadOnlyList<SquidWarning> Warnings { get; set; }
}

public class SquidResponse<T> : SquidResponse
{
    public T Data { get; set; }
}
