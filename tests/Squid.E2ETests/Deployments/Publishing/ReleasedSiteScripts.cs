using System.Text.Json;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>The scripts released versions of Squid made for a static site, as they are stored (<c>tests/Fixtures/PublishedSteps</c>).</summary>
internal static class ReleasedSiteScripts
{
    public static string Read(string version)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "PublishedSteps", $"{version}-static-site");

        if (File.Exists(path + ".sh")) return File.ReadAllText(path + ".sh");

        using var process = JsonDocument.Parse(File.ReadAllText(path + ".json"));

        return process.RootElement.GetProperty("Steps")[1].GetProperty("Actions")[0].GetProperty("Properties").GetProperty("Squid.Action.Script.ScriptBody").GetString();
    }
}
