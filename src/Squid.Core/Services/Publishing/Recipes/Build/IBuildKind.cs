using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>A kind of project that Squid builds without a Dockerfile, such as one for Node. It knows the language; building, checking and running are the same for all. A kind is stateless and reads nothing but the facts.</summary>
public interface IBuildKind : IScopedDependency
{
    /// <summary>Whether the package is a project of this kind, also when it cannot be built.</summary>
    bool Owns(PackageFacts facts);

    BuildDraft Read(PackageFacts facts);
}
