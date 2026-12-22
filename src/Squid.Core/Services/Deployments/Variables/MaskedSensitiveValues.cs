using Squid.Core.Services.Security;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.Deployments.Variables;

/// <summary>
/// A read of a variable set returns every sensitive value as <see cref="Mask"/>, and the Variables page posts the set back as read.
/// A save therefore keeps the value Squid stores for each masked secret — including an empty one, so a secret the Octopus API
/// withheld stays fillable and keeps failing the deployment preflight — and never stores the mask itself.
/// </summary>
public static class MaskedSensitiveValues
{
    public const string Mask = "***SENSITIVE***";

    /// <summary>A sensitive variable sent back holding any mask Squid writes (<see cref="SecretMasks"/>): this one, or an AI agent's answer's.</summary>
    public static bool IsMasked(VariableModel variable) => variable.IsSensitive && SecretMasks.IsMask(variable.Value);

    public static bool AnyMasked(IEnumerable<VariableModel> variables) => (variables ?? []).Any(IsMasked);

    /// <summary>
    /// Gives each masked secret the stored value of the same variable: same identity first, else the only unclaimed stored secret
    /// with that name (its scope was edited). Anything else — none, or several to choose from — is saved empty.
    /// </summary>
    public static void Restore(IReadOnlyList<VariableModel> incoming, IReadOnlyList<(VariableIdentity Identity, string Value)> stored)
        => RestoreAndTrack(incoming, stored);

    /// <summary>
    /// Restores each masked secret using the same matching rules as <see cref="Restore"/>, and returns the indices
    /// in <paramref name="incoming"/> that received a non-empty value from <paramref name="stored"/>.
    /// </summary>
    public static HashSet<int> RestoreAndTrack(IReadOnlyList<VariableModel> incoming, IReadOnlyList<(VariableIdentity Identity, string Value)> stored)
    {
        var restoredIndices = new HashSet<int>();
        if (incoming == null || incoming.Count == 0) return restoredIndices;

        var unclaimed = (stored ?? []).ToList();
        var masked = new List<(int Index, VariableModel Variable)>();

        for (var i = 0; i < incoming.Count; i++)
        {
            if (incoming[i] != null && IsMasked(incoming[i]))
                masked.Add((i, incoming[i]));
        }

        var unmatched = new List<(int Index, VariableModel Variable)>();

        foreach (var item in masked)
        {
            if (TryClaim(unclaimed, item.Variable, unclaimed.Where(s => IdentityOf(item.Variable).Matches(s.Identity)).Take(1)))
            {
                if (!string.IsNullOrEmpty(item.Variable.Value))
                    restoredIndices.Add(item.Index);
            }
            else
            {
                unmatched.Add(item);
            }
        }

        foreach (var item in unmatched)
        {
            if (TryClaim(unclaimed, item.Variable, SingleByName(unclaimed, item.Variable.Name)))
            {
                if (!string.IsNullOrEmpty(item.Variable.Value))
                    restoredIndices.Add(item.Index);
            }
            else
            {
                item.Variable.Value = string.Empty;
            }
        }

        return restoredIndices;
    }

    private static IEnumerable<(VariableIdentity Identity, string Value)> SingleByName(List<(VariableIdentity Identity, string Value)> unclaimed, string name)
    {
        var sameName = unclaimed.Where(s => string.Equals(s.Identity.Name, name, StringComparison.Ordinal)).ToList();

        return sameName.Count == 1 ? sameName : [];
    }

    private static bool TryClaim(List<(VariableIdentity Identity, string Value)> unclaimed, VariableModel variable, IEnumerable<(VariableIdentity Identity, string Value)> candidates)
    {
        var match = candidates.ToList();

        if (match.Count == 0) return false;

        unclaimed.Remove(match[0]);
        variable.Value = match[0].Value;

        return true;
    }

    private static VariableIdentity IdentityOf(VariableModel variable)
        => VariableIdentity.Of(variable.Name, variable.Type, (variable.Scopes ?? []).Select(s => (s.ScopeType, s.ScopeValue)));
}
