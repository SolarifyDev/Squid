using Squid.IntegrationTests.Services.Authorization.Frozen;

namespace Squid.E2ETests.Authorization;

/// <summary>What the frozen file says of one message sent by one caller.</summary>
public sealed class FrozenDecisions
{
    private const string File = "decisions.txt";
    private const char Allowed = 'Y';

    private readonly Dictionary<string, string> _rows = FrozenFile.Read(File).Where(line => line.Contains(" : ") && !line.StartsWith("column ", StringComparison.Ordinal)).ToDictionary(line => line[..line.IndexOf(" : ", StringComparison.Ordinal)].TrimEnd(), line => line[(line.IndexOf(" : ", StringComparison.Ordinal) + 3)..].Replace(" ", ""));

    private readonly Dictionary<string, int> _columns = FrozenCallers.All.Select((caller, i) => (caller.Name, i)).ToDictionary(x => x.Name, x => x.i);

    public bool IsAllowed(FrozenMessage message, FrozenCaller caller) => _rows[message.Name][_columns[caller.Name]] == Allowed;
}
