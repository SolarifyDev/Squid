namespace Squid.Core.Settings.Machines;

/// <summary>How long an account's "Test connection" waits for the cloud's sign-in service before reporting that it did not answer.</summary>
public class AccountConnectionTestSetting : IConfigurationSetting
{
    public const string SectionName = "AccountConnectionTest";
    public const int DefaultTimeoutSeconds = 20;

    private int _timeoutSeconds = DefaultTimeoutSeconds;

    public AccountConnectionTestSetting() { }

    public AccountConnectionTestSetting(IConfiguration configuration)
    {
        configuration.GetSection(SectionName).Bind(this);
    }

    /// <summary>Values &lt;= 0 are ignored.</summary>
    public int TimeoutSeconds
    {
        get => _timeoutSeconds;
        set { if (value > 0) _timeoutSeconds = value; }
    }

    public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);
}
