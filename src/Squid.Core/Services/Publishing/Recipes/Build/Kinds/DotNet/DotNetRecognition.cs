using System.Globalization;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;

/// <summary>Decides from a package's facts how a .NET project without a Dockerfile is built, or says in one sentence why Squid cannot. It reads nothing but the facts.</summary>
public static class DotNetRecognition
{
    // Microsoft ended both on one day.
    private static readonly Dictionary<DotNetRelease, string> SupportEnded = new() { [DotNetRelease.DotNet8] = "2026-11-10", [DotNetRelease.DotNet9] = "2026-11-10" };

    public static (DotNetBuildChoices Choices, IReadOnlyList<BuildChoice> Shown, string Problem) Read(PackageFacts facts, string runtimeBefore = null)
    {
        if (ProblemOf(facts) is { } problem) return (null, null, problem);

        var choices = new DotNetBuildChoices { Target = TargetOf(facts, BuildRuntime.VersionOf(runtimeBefore, BuildChoiceNames.DotNet)), Sdk = ReleaseOf(facts.Get(PackageFactKeys.DotNetSdk)) };
        var project = facts.Get(PackageFactKeys.DotNetProject);

        return (choices,
        [
            new() { Name = BuildChoiceNames.DotNet, Value = $"{(int)choices.Target}.0", Source = new PackageFindingSource { File = facts.Get(PackageFactKeys.DotNetTargetsFile) }, SupportEnded = SupportEnded.GetValueOrDefault(choices.Target) },
            new() { Name = BuildChoiceNames.Start, Value = project, Source = new PackageFindingSource { File = project } }
        ], null);
    }

    // Of several the newest, unless the app runs with another of them already.
    private static DotNetRelease TargetOf(PackageFacts facts, string before)
    {
        var offered = facts.Get(PackageFactKeys.DotNetTargets).Split(' ');

        return ReleaseOf(offered.Contains(before) ? before : offered[^1]);
    }

    private static DotNetRelease ReleaseOf(string version) => (DotNetRelease)int.Parse(version.Split('.')[0], CultureInfo.InvariantCulture);

    private static string ProblemOf(PackageFacts facts)
    {
        var count = facts.Get(PackageFactKeys.DotNetWebProjects);

        if (count == null) return "this version was uploaded before Squid could build .NET projects. Upload it again";

        if (Find(facts, PackageFindingKeys.SubmoduleMissing, f => f.Confidence == FindingConfidence.High) is { } submodule) return $"'{submodule.Value}' is a git submodule and its files are missing: a zip from a Git host never holds them. Upload the project with that folder filled";

        if (facts.Is(PackageFactKeys.NodeBuildScript) || facts.Is(PackageFactKeys.DotNetNeedsNode)) return "the project has a part in .NET and one that is built with Node, and Squid builds one language at a time. Add a Dockerfile to the project, then it works";

        if (count != "1") return ProblemOfCount(facts, count);

        if (Find(facts, PackageFindingKeys.PrivateRegistry, f => f.NeedsPerson && !NodeBuildInspector.FilesWithRegistries.Contains(f.Source.File)) is { } source) return $"{source.Source.File} takes packages from '{source.Value}', which is private or needs a login, and Squid cannot give the build a password yet. Add a Dockerfile to the project";

        return facts.Get(PackageFactKeys.DotNetTargets) == null ? ProblemOfTarget(facts) : null;
    }

    private static string ProblemOfCount(PackageFacts facts, string count)
    {
        if (count != "0") return $"the project has several web projects: {facts.Get(PackageFactKeys.DotNetProject)}. Upload one of them with what it needs, or add a Dockerfile";

        return Find(facts, PackageFindingKeys.Framework)?.Value switch
        {
            "blazor-wasm" => "the project runs in the browser with Blazor, which Squid cannot build yet. Add a Dockerfile to the project, then it works",
            "dotnet-worker" => "the project works in the background and answers no requests, so nobody could open it. An app needs a web project, one with 'Microsoft.NET.Sdk.Web'",
            _ => "the project has no web project, one with 'Microsoft.NET.Sdk.Web', so Squid does not know what to start. Add a Dockerfile to the project, then it works"
        };
    }

    private static string ProblemOfTarget(PackageFacts facts)
    {
        var project = facts.Get(PackageFactKeys.DotNetProject);

        return facts.Get(PackageFactKeys.DotNetTargetsAsked) is { } asked
            ? $"{project} is for {asked}, and Squid builds for .NET 8 to 11 on Linux. Set its TargetFramework to net10.0 and upload the project again, or add a Dockerfile"
            : $"Squid did not find which .NET {project} is for. Write <TargetFramework>net10.0</TargetFramework> into that file, then upload the project again";
    }

    private static PackageFinding Find(PackageFacts facts, string key, Func<PackageFinding, bool> also = null) => facts.Findings?.Find(f => f.Key == key && (also == null || also(f)));
}
