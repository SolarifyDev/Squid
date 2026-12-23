using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class TwoFactorFactorProviderRegistry : ITwoFactorFactorProviderRegistry
{
    private readonly Dictionary<string, ITwoFactorFactorProvider> _providers;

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
    }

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
