using Squid.Core.Setup.Secrets;
using Squid.Core.Settings.System;

namespace Squid.Api.Setup;

public static class PublishedSecretHost
{
    /// <summary>
    /// Replaces published secrets inside the host's own configuration build. Registered last, so the decision is made against every source the
    /// host loaded, in the host's precedence (appsettings, appsettings.{Environment}.json, user secrets, environment variables, command line,
    /// the data directory file), and the replacement is layered on top only when the merged value is missing or published. The configuration the
    /// DI module was built from is a separate instance, so each replacement is copied into it too. Run it after the schema is migrated.
    /// </summary>
    public static IHostBuilder ReplacePublishedSecrets(this IHostBuilder host, IConfiguration moduleConfiguration) =>
        host.ConfigureAppConfiguration((context, builder) =>
        {
            var effective = builder.Build();
            var replacements = PublishedSecretReplacer.Resolve(effective, new SquidConnectionString(effective).Value, context.HostingEnvironment.IsDevelopment());

            builder.AddInMemoryCollection(replacements);

            foreach (var replacement in replacements) moduleConfiguration[replacement.Key] = replacement.Value;
        });
}
