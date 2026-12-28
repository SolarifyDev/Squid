using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>An image a Dockerfile starts from, and the line (from 1) that names it.</summary>
internal sealed record BaseImage(string Name, int Line);

/// <summary>A Dockerfile of the project. <see cref="Words"/> are what its name, or its folder's, says about it: none for the one at the top.</summary>
internal sealed record ProjectDockerfile(string Path, string[] Words, bool HasNameOfItsOwn, IReadOnlyList<BaseImage> Images, int? Port)
{
    /// <summary>The file, itself or another, that makes it look like a base image; null when it does not.</summary>
    public (string File, int? Line)? BaseBecauseOf { get; init; }

    public bool IsBase => BaseBecauseOf != null;

    /// <summary>The same program made another way (<c>Dockerfile.dev</c>), and not one more.</summary>
    public bool IsVariant => HasNameOfItsOwn && Words.Any(ProjectDockerfiles.VariantWords.Contains);
}

/// <summary>Every Dockerfile of a project, whatever it is called, and which of them only make an image the others start from.</summary>
internal static class ProjectDockerfiles
{
    public const string AtTheTop = "Dockerfile";

    /// <summary>In this order, so that the plain names keep the count of files they always had.</summary>
    public static readonly string[] FilesToRead = [AtTheTop, "*/Dockerfile", "*Dockerfile", "*/Dockerfile.*"];

    public static readonly HashSet<string> VariantWords = new(StringComparer.Ordinal) { "DEV", "DEVELOP", "DEVELOPMENT", "LOCAL", "PROD", "PRODUCTION", "RELEASE", "STAGING", "TEST", "TESTS", "TESTING", "CI", "DEBUG", "ALPINE", "SLIM", "DEBIAN", "UBUNTU", "WINDOWS", "LINUX", "ARM", "ARM64", "AMD64", "X64" };

    private const string BaseWord = "BASE";

    // What stands beside a Dockerfile without being one that is used.
    private static readonly string[] OtherEndings = [".dockerignore", ".md", ".txt", ".j2", ".jinja", ".erb", ".tpl", ".tmpl", ".template", ".example", ".sample", ".bak", ".old", ".orig"];

    private static readonly string[] ForeignFolders = ["test", "tests", "example", "examples", "sample", "samples", "docs"];

    // A folder of these says where the Dockerfile is kept, not what it makes.
    private static readonly string[] FoldersForDockerfiles = [".docker", "docker", "build", "deploy", "deployment", "ci"];

    private static readonly Regex From = StackRules.Pattern(@"^\s*FROM\s+(?:--\S+\s+)*(?<image>[^\s#]+)(?:\s+AS\s+(?<stage>\S+))?", RegexOptions.IgnoreCase);

    public static IReadOnlyList<ProjectDockerfile> Of(PackageInspectionContext context)
    {
        var files = FilesToRead.SelectMany(context.TextsOf).DistinctBy(f => f.Path).Where(f => IsOneOfTheProject(f.Path)).Select(Read).Where(f => f.Images.Count > 0).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();

        return files.Select(f => f with { BaseBecauseOf = BecauseOf(f, files) }).ToList();
    }

    /// <summary>Whether a file the project names is there. Of a very large project not every name is known, and then nothing is called missing.</summary>
    public static bool MayBeThere(PackageInspectionContext context, string path) => context.HasFile(path) || context.Facts.Is(PackageFactKeys.FilesTruncated);

    /// <summary>Whether the image has the name of what this Dockerfile makes. The file that makes an image is never named by the one that uses it, so this is a guess.</summary>
    public static bool Makes(ProjectDockerfile file, BaseImage image)
    {
        var words = VariableName.WordsOf(NameOf(image.Name));

        if (file.Words.Length == 0 || words.Length < file.Words.Length) return false;

        // "shop-base" is what the file "Base" makes. Without that word the whole name has to be the same, and be more than the name of a public image such as node.
        if (file.Words.Contains(BaseWord)) return words[^file.Words.Length..].SequenceEqual(file.Words);

        return words.SequenceEqual(file.Words) && (words.Length > 1 || image.Name.Contains('/'));
    }

    private static bool IsOneOfTheProject(string path)
    {
        var folders = path.Split('/')[..^1];

        return !OtherEndings.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !folders.Any(f => ForeignFolders.Contains(f, StringComparer.OrdinalIgnoreCase) || (f.StartsWith('.') && !FoldersForDockerfiles.Contains(f, StringComparer.OrdinalIgnoreCase)));
    }

    private static ProjectDockerfile Read(PackageTextFile file)
    {
        var own = OwnName(file.Path[(file.Path.LastIndexOf('/') + 1)..]);

        return new ProjectDockerfile(file.Path, VariableName.WordsOf(own.Length > 0 ? own : FolderName(file.Path)), own.Length > 0, ImagesOf(file.Text), PortOf(file.Text));
    }

    // WebApiDockerfile, api.Dockerfile, Dockerfile.api. Empty for a plain Dockerfile.
    private static string OwnName(string name)
    {
        if (name.EndsWith(AtTheTop, StringComparison.OrdinalIgnoreCase)) return name[..^AtTheTop.Length].Trim('.', '-', '_');

        return name[AtTheTop.Length..].Trim('.');
    }

    private static string FolderName(string path) => path.Split('/')[..^1].LastOrDefault(f => !FoldersForDockerfiles.Contains(f, StringComparer.OrdinalIgnoreCase)) ?? string.Empty;

    // An image that is a stage of the same file is none.
    private static List<BaseImage> ImagesOf(string text)
    {
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var images = new List<BaseImage>();

        foreach (var (match, line) in ManifestReader.Matches(From, text))
        {
            if (!stages.Contains(match.Groups["image"].Value)) images.Add(new BaseImage(match.Groups["image"].Value, line));

            stages.Add(match.Groups["stage"].Value);
        }

        return images;
    }

    private static int? PortOf(string text) => DockerfileInspector.FirstExposedPort(text) is { } port ? int.Parse(port, CultureInfo.InvariantCulture) : null;

    private static (string File, int? Line)? BecauseOf(ProjectDockerfile file, IReadOnlyList<ProjectDockerfile> all)
    {
        foreach (var other in all.Where(o => o.Path != file.Path))
            if (other.Images.FirstOrDefault(i => Makes(file, i)) is { } image) return (other.Path, image.Line);

        return file.Words.Contains(BaseWord) ? (file.Path, null) : null;
    }

    // Without its registry, tag and digest. What a variable stands for is not known, but beside it the name may still be written out.
    private static string NameOf(string image)
    {
        var name = image[(image.LastIndexOf('/') + 1)..].Split('@')[0].Split(':')[0];

        return name.Contains('$') ? string.Empty : name;
    }
}
