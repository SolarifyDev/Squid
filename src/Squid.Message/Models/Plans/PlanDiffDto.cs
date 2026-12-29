using System.Text.Json;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Plans;

/// <summary>
/// What an update or delete would change, against the resource as it is now (the canonical read on the same route, sent as the caller).
/// <see cref="UnavailableReason"/> says why there is no diff: <see cref="NoReadCounterpart"/>, <see cref="ReadDenied"/>, <see cref="NotFound"/>,
/// <see cref="UnresolvedReference"/> or <see cref="ReadFailed"/>. For a delete, every current field is listed with no requested value.
/// </summary>
public class PlanDiffDto
{
    public const string NoReadCounterpart = "NoReadCounterpart";

    public const string ReadDenied = "ReadDenied";

    public const string NotFound = "NotFound";

    public const string UnresolvedReference = "UnresolvedReference";

    public const string ReadFailed = "ReadFailed";

    public bool Available { get; set; }

    public string UnavailableReason { get; set; }

    public List<PlanFieldChangeDto> Changes { get; set; } = [];
}

/// <summary>One field that differs, by its JSON pointer <see cref="Path"/>. A secret field is listed only as set: <see cref="IsSecret"/> with neither value.</summary>
public class PlanFieldChangeDto
{
    public string Path { get; set; }

    [NotLogged]
    public JsonElement? Current { get; set; }

    [NotLogged]
    public JsonElement? Requested { get; set; }

    public bool IsSecret { get; set; }
}
