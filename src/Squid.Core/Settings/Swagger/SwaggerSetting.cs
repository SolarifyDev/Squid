namespace Squid.Core.Settings.Swagger;

/// <summary>
/// Controls whether the Swagger UI and its JSON endpoint (<c>/swagger</c>) are exposed.
/// Hidden by default across all environments; set <c>Swagger:Enabled</c> to <c>true</c> to expose it.
/// </summary>
public class SwaggerSetting : IConfigurationSetting
{
    public const string SectionName = "Swagger";

    public SwaggerSetting() { }

    public SwaggerSetting(IConfiguration configuration)
    {
        configuration?.GetSection(SectionName).Bind(this);
    }

    public bool Enabled { get; set; }
}
