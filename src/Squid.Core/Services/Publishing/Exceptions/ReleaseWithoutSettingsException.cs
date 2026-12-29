using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>The version has a release, which stays as it was made, and that was without something this publish asks for. Nothing was changed. The same files can be published with it as another version.</summary>
/// <param name="missing">One of <see cref="ReleaseSettings"/>.</param>
public sealed class ReleaseWithoutSettingsException(string field, string missing, string reason) : RecipeInputInvalidException(field, reason)
{
    public const string ErrorKind = "release_without_settings";

    public string Missing { get; } = missing;
}
