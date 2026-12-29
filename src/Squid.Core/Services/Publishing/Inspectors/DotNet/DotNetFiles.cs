namespace Squid.Core.Services.Publishing.Inspectors.DotNet;

/// <summary>How a web project is told from the others. The build looks for it again inside its container, with these same patterns, so both have to mean the same to .NET and to <c>grep -E</c>.</summary>
public static class DotNetFiles
{
    public const string WebProject = @"[^A-Za-z.]Microsoft\.NET\.Sdk\.Web[^A-Za-z.]";
    public const string TestProject = @"Microsoft\.NET\.Test\.Sdk|<IsTestProject> *true";
}
