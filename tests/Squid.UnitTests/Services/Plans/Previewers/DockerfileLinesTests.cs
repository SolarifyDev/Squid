using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Api.Mcp;
using Squid.Core.Services.Plans.Previewers.Publishing;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>What whoever approves a publish reads of the Dockerfile the app was given: all of it.</summary>
public class DockerfileLinesTests
{
    private static PublishPreviewDto Publish(string text, bool own = false, bool startsAsImage = false) => new()
    {
        PackageId = "Acme.Web", Version = "1.2.3", RecipeKind = "dockerfile",
        Project = new PublishPreviewProjectDto { Name = "Acme.Web", IsNew = true },
        Release = new PublishPreviewReleaseDto { Version = "1.2.3", IsNew = true },
        Deployment = new PublishPreviewDeploymentDto { EnvironmentName = "Production" },
        Build = new BuildDescription { Kind = BuildDescriptionKinds.Dockerfile, Dockerfile = text, DockerfileSha256 = "ab12", UsesOwnDockerfile = own, StartsAsItsImageDoes = startsAsImage }
    };

    public static TheoryData<string> FullTexts()
    {
        const int max = 16 * 1024;
        const string start = "FROM nginx:1.27\n";

        return new TheoryData<string>
        {
            start + "RUN " + new string('x', max - start.Length - 5) + "\n",                                                   // one line
            start + string.Concat(Enumerable.Repeat("#\n", (max - start.Length) / 2)),                                          // as many lines as there can be
            start + "RUN echo" + new string('\t', max - start.Length - 10) + "x\n",                                             // characters that are shown as six
            start + "RUN echo " + string.Concat(Enumerable.Repeat("😀", (max - start.Length - 10) / 4)),                        // characters that must not be cut in two
            start + string.Join('\n', Enumerable.Range(0, 300).Select(i => $"RUN echo {i} {new string('y', 30)}")) + "\n\nCMD [\"nginx\"]"
        };
    }

    // Through what is stored for an approval and through what a person reads, both as they are in use: put together again it has to be the text.
    [Theory]
    [MemberData(nameof(FullTexts))]
    public void TheWholeText_IsShown_WhateverItLooksLike(string text)
    {
        new AppDockerfileCheck().Check(text).Problems.ShouldNotContain(p => p.Problem.Contains("longer"), "the sample has to be one that is taken");
        Encoding.UTF8.GetByteCount(text).ShouldBeGreaterThan(10_000);

        var confirmation = new PlanConfirmationDto { PlanId = "p", Operations = [new PlanOperationSummaryDto { Summary = "s", OperationId = "o", Details = PublishPackagePreviewer.DetailsOf(Publish(text)).ToList() }] };
        var stored = JsonSerializer.Deserialize<PlanConfirmationDto>(JsonSerializer.Serialize(confirmation));

        var read = new StringBuilder();

        foreach (System.Text.RegularExpressions.Match line in Regex.Matches(McpConfirmation.Summary(stored), @"^   - Dockerfile line (\d+)(, which goes on)?: (.*)$", RegexOptions.Multiline))
        {
            if (!line.Groups[2].Success && line.Groups[1].Value != "1") read.Append('\n');

            read.Append(line.Groups[3].Value.Replace("\\u0009", "\t"));
        }

        read.ToString().ShouldBe(text.EndsWith('\n') ? text[..^1] : text);
    }

    [Theory]
    [InlineData(false, "The project has no Dockerfile, so build the one the app was given (SHA-256 ab12):")]
    [InlineData(true, "Build the project's own Dockerfile. The one the app was given is kept and not used (SHA-256 ab12):")]
    public void TheDetails_SayWhichOneIsBuilt(bool own, string said) => PublishPackagePreviewer.DetailsOf(Publish("FROM a\n", own)).ShouldContain(said);

    [Fact]
    public void TheDetails_SayWhatIsNotInTheText()
    {
        PublishPackagePreviewer.DetailsOf(Publish("FROM a\n", startsAsImage: true)).ShouldContain(l => l.Contains("does not say how the app starts"));

        var publish = Publish(null);
        publish.Build = null;
        PublishPackagePreviewer.DetailsOf(publish).ShouldNotContain(l => l.Contains("Dockerfile"));
        (publish.TakesDockerfileAway, publish.LeavesDockerfileUnused) = (true, false);
        PublishPackagePreviewer.DetailsOf(publish).ShouldContain("Take away the Dockerfile the app was given");
        (publish.TakesDockerfileAway, publish.LeavesDockerfileUnused) = (false, true);
        PublishPackagePreviewer.DetailsOf(publish).ShouldContain("The Dockerfile the app was given is kept and not used: this version is published with another recipe");
    }

    [Fact]
    public void ARefusal_NamesTheFieldOfTheRequest() => PublishPackagePreviewer.BlockerOf(DockerfileOfApp.Refused("no")).Field.ShouldBe("dockerfile");
}
