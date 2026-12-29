using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>A kind of project that Squid builds without a Dockerfile, such as one for Node. It knows the language; building, checking and running are the same for all. A kind is stateless and reads nothing but the facts.</summary>
public interface IBuildKind : IScopedDependency
{
    /// <summary>The language, as the findings of a package name it.</summary>
    string Language { get; }

    /// <summary>The language, as a person writes it.</summary>
    string Title { get; }

    /// <summary>Whether the package is a project of this kind, also when it cannot be built. Of several kinds, the one with the language of the project's first framework is asked.</summary>
    bool Owns(PackageFacts facts);

    /// <param name="facts">What is known of the package.</param>
    /// <param name="runtimeBefore">What the app was built with the last time (see <see cref="BuildRuntime"/>), to be kept where the project allows it; null when there is none.</param>
    BuildDraft Read(PackageFacts facts, string runtimeBefore = null);
}
