using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Squid.Calamari.Commands;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The <c>Squid.Action.*</c> keys each consumer of action properties names in its source: the renderers, script builders, Calamari and the
/// PowerShell scripts read keys as <em>variables</em> (every action property is exported as a variable), which the handler probe cannot see.
/// A key counts when the file spells it as a literal or names a constant holding it (<c>SpecialVariables.Action.ScriptBody</c>,
/// <c>KubernetesProperties.Namespace</c>, …). Comment lines and key prefixes (<c>Squid.Action.OpenClaw.</c>) are skipped; descriptor and spec files are not consumers.
/// </summary>
internal static class ActionPropertyKeySources
{
    private static readonly Regex Literal = new(@"Squid\.Action\.[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)*(?![.\w])", RegexOptions.Compiled);

    private static readonly Regex QualifiedMember = new(@"\b([A-Za-z_]\w*)\.(?=([A-Za-z_]\w*)\b)", RegexOptions.Compiled);

    private static readonly string[] SpecFileSuffixes = ["ActionTypeDescriptor.cs", "ActionTypeDescriptors.cs", "ActionTypeSpecs.cs", "ActionPropertySpecs.cs"];

    private static readonly IReadOnlyDictionary<(string Type, string Member), string> Constants = BuildConstants();

    internal static string RepositoryRoot { get; } = FindRepositoryRoot();

    /// <summary>The keys the files under <paramref name="relativePaths"/> (folders are walked for .cs, .ps1, .sh and .py files) refer to, by file.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlySet<string>> KeysByFile(IEnumerable<string> relativePaths) => relativePaths
        .SelectMany(Files)
        .Distinct()
        .ToDictionary(f => Path.GetRelativePath(RepositoryRoot, f).Replace('\\', '/'), KeysIn);

    private static IEnumerable<string> Files(string relativePath)
    {
        var path = Path.Combine(RepositoryRoot, relativePath);

        if (File.Exists(path)) return [path];

        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Consumer path {relativePath} no longer exists; update the consumer table");

        return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(IsSource).Where(f => !SpecFileSuffixes.Any(s => f.EndsWith(s, StringComparison.Ordinal)));
    }

    private static bool IsSource(string file) => Path.GetExtension(file) is ".cs" or ".ps1" or ".sh" or ".py" && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");

    private static IReadOnlySet<string> KeysIn(string file)
    {
        var code = File.ReadAllLines(file).Where(l => !IsComment(l)).ToList();
        var literals = code.SelectMany(l => Literal.Matches(l)).Select(m => m.Value);
        var constants = code.SelectMany(l => QualifiedMember.Matches(l)).Select(m => Constants.GetValueOrDefault((m.Groups[1].Value, m.Groups[2].Value))).Where(v => v != null);

        return literals.Concat(constants).ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsComment(string line)
    {
        var trimmed = line.TrimStart();

        return trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal) || trimmed.StartsWith('#') && !trimmed.StartsWith("#{", StringComparison.Ordinal);
    }

    private static IReadOnlyDictionary<(string Type, string Member), string> BuildConstants()
    {
        var assemblies = new[] { typeof(SpecialVariables).Assembly, typeof(IActionHandler).Assembly, typeof(RunScriptCommand).Assembly };

        return assemblies.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (Type: t.Name, Member: f.Name, Value: (string)f.GetRawConstantValue())))
            .Where(c => c.Value != null && c.Value.StartsWith("Squid.Action.", StringComparison.Ordinal))
            .GroupBy(c => (c.Type, c.Member))
            .ToDictionary(g => g.Key, g => g.First().Value);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
