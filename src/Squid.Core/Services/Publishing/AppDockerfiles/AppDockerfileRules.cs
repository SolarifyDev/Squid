using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>What a Dockerfile written for an app may say, as data. An instruction or flag that is not here is refused, so one that Docker learns later is not used unseen.</summary>
internal static class AppDockerfileRules
{
    public const int MaxBytes = 16 * 1024;

    /// <summary>A person can act on so many at once.</summary>
    public const int MaxProblems = 10;

    /// <summary>The instructions that may be used, each with every flag it may have.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Flags = new Dictionary<string, string[]>
    {
        ["FROM"] = ["platform"],
        ["ARG"] = [],
        ["ENV"] = [],
        ["LABEL"] = [],
        ["WORKDIR"] = [],
        ["COPY"] = ["from", "chown", "chmod", "link"],
        ["RUN"] = ["mount"],
        ["USER"] = [],
        ["EXPOSE"] = [],
        ["VOLUME"] = [],
        ["STOPSIGNAL"] = [],
        ["HEALTHCHECK"] = ["interval", "timeout", "start-period", "start-interval", "retries"],
        ["ENTRYPOINT"] = [],
        ["CMD"] = []
    };

    /// <summary>Instructions Docker knows and an app's text may not use, with what to write instead.</summary>
    public static readonly IReadOnlyDictionary<string, string> Instead = new Dictionary<string, string>
    {
        ["ADD"] = "Use COPY for files of the project, and RUN with curl or wget for a download.",
        ["ONBUILD"] = "Write the instruction itself, without ONBUILD.",
        ["MAINTAINER"] = "Remove the line, or use LABEL.",
        ["SHELL"] = "Remove the line, and name the other shell in the RUN line that needs it: RUN bash -c '...'."
    };

    /// <summary>What a cache mount may say. <c>from</c> and <c>source</c> would bring in another image.</summary>
    public static readonly string[] CacheMountKeys = ["type", "id", "target", "dst", "destination", "sharing", "uid", "gid", "mode", "ro", "readonly", "rw", "readwrite"];

    /// <summary>Lines that look like comments and change how Docker reads all the others.</summary>
    public static readonly Regex Directive = new(@"^#\s*(syntax|escape|check)\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static readonly Regex Platform = new(@"^[a-z0-9]+/[a-z0-9_]+(/v[0-9]+)?\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static readonly Regex StageName = new(@"^[a-z][a-z0-9\-_.]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
