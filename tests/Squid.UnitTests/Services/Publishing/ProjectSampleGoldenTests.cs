using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Publishing.Recipes;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>
/// For one small project of every supported kind (<c>tests/Fixtures/ProjectSamples</c>), everything Squid finds in it and what it proposes to do with it, compared with a recorded
/// answer. A change of a rule shows here as the samples it changes. The same sample is given as a zip, and as a tar.gz with everything in one folder.
/// </summary>
public class ProjectSampleGoldenTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProjectSamples");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new JsonStringEnumConverter() } };

    public static TheoryData<string> Samples() => new(Directory.GetFiles(Folder, "*.txt").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Sample_GivesTheRecordedFactsAndPlan(string sample)
    {
        var actual = await DescribeAsync(await Inspect.ZipAsync(Read(sample)));
        var recorded = Path.Combine(Folder, sample + ".golden.json");

        if (!File.Exists(recorded) || Normalised(await File.ReadAllTextAsync(recorded)) != Normalised(actual)) await File.WriteAllTextAsync(Path.Combine(Folder, sample + ".actual.json"), actual);

        File.Exists(recorded).ShouldBeTrue($"no recorded answer for {sample}; what was found is in {Folder}/{sample}.actual.json");
        Normalised(actual).ShouldBe(Normalised(await File.ReadAllTextAsync(recorded)), $"when the change is meant, copy {Folder}/{sample}.actual.json over tests/Fixtures/ProjectSamples/{sample}.golden.json");
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task Sample_InOneFolder_GivesTheSameFindings(string sample)
    {
        var plain = await Inspect.ZipAsync(Read(sample));
        var wrapped = await Inspect.TarGzAsync(Read(sample).Select(f => ("project-main/" + f.Name, f.Content)).ToArray());

        JsonSerializer.Serialize(wrapped.Findings).ShouldBe(JsonSerializer.Serialize(plain.Findings));
        JsonSerializer.Serialize(wrapped.Variables).ShouldBe(JsonSerializer.Serialize(plain.Variables));
    }

    private static (string Name, string Content)[] Read(string sample)
    {
        var parts = Regex.Split(File.ReadAllText(Path.Combine(Folder, sample + ".txt")).ReplaceLineEndings("\n"), "^-- (.+) --\n", RegexOptions.Multiline);

        return parts.Skip(1).Chunk(2).Select(p => (p[0], p[1])).ToArray();
    }

    private static async Task<string> DescribeAsync(PackageFacts facts)
    {
        var recipes = RecipeCatalogGuardTests.Recipes();
        var plans = new List<object>();

        foreach (var candidate in new DeployRecipeRegistry(recipes).Select(facts).Candidates)
        {
            plans.Add(await PlanAsync(recipes.Single(r => r.Kind == candidate.Kind), candidate, facts));
        }

        return JsonSerializer.Serialize(new { facts.Values, facts.Findings, facts.Variables, facts.Parts, Plans = plans }, Json);
    }

    private static async Task<object> PlanAsync(IDeployRecipe recipe, RecipeCandidate candidate, PackageFacts facts)
    {
        try
        {
            var plan = await recipe.RenderAsync(RecipeFacts.Context(facts), CancellationToken.None);

            return new { candidate.Kind, candidate.Score, candidate.Reasons, Steps = plan.Steps.Select(s => s.Name), Inputs = plan.Inputs.Select(i => new { i.Name, i.Type, i.Optional }) };
        }
        catch (RecipeInputInvalidException ex)
        {
            return new { candidate.Kind, candidate.Score, candidate.Reasons, Problem = ex.Message };
        }
    }

    private static string Normalised(string json) => json.ReplaceLineEndings("\n").Trim();
}
