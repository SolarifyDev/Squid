using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// The XML documentation files whose <c>&lt;summary&gt;</c> text describes operations and schemas. Each is published next to the app; one that is
/// missing (a trimmed deployment) is skipped, and the document is then generated without those descriptions.
/// </summary>
public static class XmlCommentFiles
{
    public static readonly IReadOnlyList<string> AssemblyNames = ["Squid.Api", "Squid.Message"];

    public static IReadOnlyList<string> Present(string directory) => AssemblyNames.Select(n => Path.Combine(directory, $"{n}.xml")).Where(File.Exists).ToList();

    public static void IncludePresent(SwaggerGenOptions options, string directory)
    {
        foreach (var path in Present(directory)) options.IncludeXmlComments(path, includeControllerXmlComments: true);
    }
}
