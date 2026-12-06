using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The whole catalog, pinned as JSON: any change to a type, key, default, allowed value or help line shows up in review as a diff of
/// <c>ActionTypeCatalog.approved.json</c>. On a mismatch the test writes <c>ActionTypeCatalog.received.json</c> next to it; review it and
/// copy it over the approved file when the change is intended.
/// </summary>
public class ActionTypeCatalogSnapshotTests
{
    private const string Folder = "tests/Squid.UnitTests/Services/Deployments/Execution/ActionTypes";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [Fact]
    public void Catalog_MatchesTheApprovedSnapshot()
    {
        var received = JsonSerializer.Serialize(ActionTypeCatalog.Specs, Options).ReplaceLineEndings("\n") + "\n";
        var folder = Path.Combine(RepositoryRoot(), Folder);
        var approvedPath = Path.Combine(folder, "ActionTypeCatalog.approved.json");
        var approved = File.Exists(approvedPath) ? File.ReadAllText(approvedPath).ReplaceLineEndings("\n") : null;

        if (received == approved) return;

        File.WriteAllText(Path.Combine(folder, "ActionTypeCatalog.received.json"), received);

        approved.ShouldBe(received, $"The action type catalog changed. Review {Folder}/ActionTypeCatalog.received.json and, if intended, copy it over ActionTypeCatalog.approved.json.");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Squid.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Squid.sln not found above the test output directory");
    }
}
