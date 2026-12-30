using System.Globalization;

namespace Squid.Core.Settings.Scripts;

public sealed class RunScriptSetting : IConfigurationSetting
{
    public const int DefaultTarMaxScanMiB = 512;
    public const string TarMaxScanMiBKey = "RunScript:TarMaxScanMiB";

    public RunScriptSetting() { }

    public RunScriptSetting(IConfiguration configuration)
    {
        if (int.TryParse(configuration[TarMaxScanMiBKey]?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit > 0)
            TarMaxScanMiB = limit;
    }

    public int TarMaxScanMiB { get; } = DefaultTarMaxScanMiB;
}
