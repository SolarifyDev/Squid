using System.Linq;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

internal static class RecipeFacts
{
    public static PackageFacts Of(params (string Key, string Value)[] values)
    {
        var facts = new PackageFacts();

        foreach (var (key, value) in values) facts.Values[key] = value;

        return facts;
    }

    public static (string, string) Static() => (PackageFactKeys.MarkerIndexHtml, PackageFactKeys.True);

    public static (string, string) StaticDir(string dir) => (PackageFactKeys.MarkerIndexHtmlDir, dir);

    public static (string, string) Dockerfile() => (PackageFactKeys.MarkerDockerfile, PackageFactKeys.True);

    public static (string, string) Root(string root) => (PackageFactKeys.ArchiveRoot, root);

    /// <summary>A Node project Squid can build: a site, or an app that starts with server.js.</summary>
    public static PackageFacts Node(bool site, params (string Key, string Value)[] more)
    {
        var facts = Of([(PackageFactKeys.NodePackageJson, PackageFactKeys.True), (PackageFactKeys.NodeBuildScript, PackageFactKeys.True), (PackageFactKeys.NodeLockFile, "package-lock.json"), (PackageFactKeys.NodePackageManager, "npm"), .. more]);

        facts.Findings = [site ? Finding(PackageFindingKeys.Framework, "vite") : Finding(PackageFindingKeys.NodeStart, "server.js")];

        return facts;
    }

    private static PackageFinding Finding(string key, string value) => new() { Key = key, Value = value, Source = new PackageFindingSource { File = "package.json" } };

    public static RecipeRenderContext Context(PackageFacts facts, string packageId = "Acme.Web", params string[] roles)
    {
        return new RecipeRenderContext { PackageId = packageId, Facts = facts, TargetRoles = roles.Length == 0 ? ["web"] : roles.ToList() };
    }

    public static string ScriptOf(DeploymentPlan plan) => plan.Steps[1].Actions[0].Properties["Squid.Action.Script.ScriptBody"];
}
