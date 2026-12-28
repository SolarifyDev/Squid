using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>What a proposal is held against: the texts the model was sent, as it was sent them, the names of the package's files, and what is known without it.</summary>
internal sealed class AdviceEvidence(IReadOnlyCollection<string> names, IEnumerable<string> known)
{
    private readonly HashSet<string> _names = new(names, StringComparer.Ordinal);
    private readonly HashSet<string> _known = new(known, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _lines = new(StringComparer.Ordinal);

    public static string KeyOf(string kind, string name) => kind == PackageProposalKinds.Variable ? $"{kind}:{name}" : kind;

    public void Sent(PackageTextContent file) => _lines[file.Path] = file.Text.Split('\n');

    public bool HasFile(string path) => _names.Contains(path);

    public bool WasSent(string path) => _lines.ContainsKey(path);

    /// <summary>The line, from 1; null when the file does not have it.</summary>
    public string LineOf(string path, int number) => _lines.TryGetValue(path, out var lines) && number >= 1 && number <= lines.Length ? lines[number - 1].TrimEnd('\r') : null;

    public bool Anywhere(string path, Func<string, bool> holds) => _lines.TryGetValue(path, out var lines) && lines.Any(holds);

    public bool IsKnown(string kind, string name) => _known.Contains(KeyOf(kind, name));

    /// <summary>Each thing is suggested once: the first that holds is the one.</summary>
    public void Accept(PackageProposal proposal) => _known.Add(KeyOf(proposal.Kind, proposal.Name));
}
