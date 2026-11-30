namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>Providers by name. Adding a cloud is adding a provider to the list, never a change here.</summary>
public sealed class KubeProviderRegistry<T>(IEnumerable<T> providers) where T : IKubeProvider
{
    private readonly IReadOnlyDictionary<string, T> _byName = providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Names => _byName.Keys.ToList();

    public T Resolve(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new KubeCredentialException($"--provider is required. Known providers: {string.Join(", ", Names)}.");

        return _byName.TryGetValue(name, out var provider) ? provider : throw new KubeCredentialException($"Unknown credential provider '{name}'. Known providers: {string.Join(", ", Names)}.");
    }
}
