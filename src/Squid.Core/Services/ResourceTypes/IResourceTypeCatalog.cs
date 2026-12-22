using Squid.Message.Models.ResourceTypes;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// The types one kind of resource can be created as, each with the fields it reads (<see cref="ResourceTypeDto"/>), derived from the code that
/// reads them. A catalog has a parameterless constructor and holds no state: <see cref="ResourceTypeCatalogs"/> finds every one, so a new kind
/// is a new class here and nothing else.
/// </summary>
public interface IResourceTypeCatalog
{
    /// <summary>The kind it is served under (<c>ResourceTypeKinds</c>), as the messages' <c>[ResourceTypeDiscriminator]</c> names it.</summary>
    string Kind { get; }

    string Summary { get; }

    /// <summary>The JSON name of the field that names the type in a create or update.</summary>
    string Discriminator { get; }

    IReadOnlyList<ResourceTypeDto> Types { get; }
}
