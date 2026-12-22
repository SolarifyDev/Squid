using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class TwoFactorFactorProviderRegistry : ITwoFactorFactorProviderRegistry
{
    private readonly Dictionary<string, ITwoFactorFactorProvider> _providers;
    private readonly IReadOnlyList<string> _supportedFactorTypes;

    public TwoFactorFactorProviderRegistry(IEnumerable<ITwoFactorFactorProvider> providers)
    {
        _providers = new Dictionary<string, ITwoFactorFactorProvider>(StringComparer.OrdinalIgnoreCase);

        if (providers != null)
        {
            foreach (var provider in providers)
            {
                if (provider == null || string.IsNullOrWhiteSpace(provider.FactorType))
                    continue;

                _providers[provider.FactorType.Trim()] = provider;
            }
        }

        _supportedFactorTypes = _providers.Keys.ToArray();
    }

    public IReadOnlyCollection<string> SupportedFactorTypes => _supportedFactorTypes;

    public ITwoFactorFactorProvider GetRequired(string factorType)
    {
        var normalized = string.IsNullOrWhiteSpace(factorType)
            ? MfaFactorTypes.Totp
            : factorType.Trim();

        if (_providers.TryGetValue(normalized, out var provider))
            return provider;

        throw new MfaUnsupportedFactorException(normalized);
    }
}
