using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class TwoFactorFactorProviderRegistry : ITwoFactorFactorProviderRegistry
{
    private readonly Dictionary<string, ITwoFactorFactorProvider> _providers;
    private readonly IReadOnlyList<string> _supportedFactorTypes;
    private readonly string _defaultFactorType;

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

        _supportedFactorTypes = _providers.Values
            .Select(p => p.FactorType.Trim())
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _defaultFactorType = _providers.TryGetValue(MfaFactorTypes.Totp, out var totp)
            ? totp.FactorType.Trim()
            : _supportedFactorTypes.FirstOrDefault();
    }

    public IReadOnlyList<string> SupportedFactorTypes => _supportedFactorTypes;

    public string DefaultFactorType => _defaultFactorType;

    public ITwoFactorFactorProvider GetRequired(string factorType)
    {
        var normalized = string.IsNullOrWhiteSpace(factorType)
            ? _defaultFactorType
            : factorType.Trim();

        if (!string.IsNullOrEmpty(normalized) && _providers.TryGetValue(normalized, out var provider))
            return provider;

        throw new MfaUnsupportedFactorException(normalized ?? string.Empty);
    }
}
