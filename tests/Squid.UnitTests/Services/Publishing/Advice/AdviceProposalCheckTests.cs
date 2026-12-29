using Squid.Core.Services.Publishing.Advice;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Advice;

/// <summary>Which proposals of a model a person gets to see. The file it read is a stranger's, so a proposal only counts for what the package itself shows.</summary>
public class AdviceProposalCheckTests
{
    private const string Server = "server.js";
    private const string Settings = "appsettings.json";

    private readonly AdviceEvidence _evidence = Evidence();

    private static AdviceEvidence Evidence(params string[] known)
    {
        var evidence = new AdviceEvidence(["Dockerfile", "api/Dockerfile", "WebApiDockerfile", Server, "notes.txt"], known);

        evidence.Sent(new PackageTextContent(Server, "const port = process.env.PORT || 3000;\r\napp.get('/healthz', ok);\nconst level = env.LOG_LEVEL || 'info';\nconst key = env.MAIL_API_KEY;\nconst x = env.GREETING || 'k3v9x2m7';\nPORT 08080 70000 8080a\n// '/../x' '//evil' '/a b'", 0));
        evidence.Sent(new PackageTextContent(Settings, "{\n  \"Redis\": {\n    \"Host\": \"cache\"\n  },\n  \"Hosting\": \"Api\"\n}", 0));

        return evidence;
    }

    private static PackageProposal Port(string value = "3000", string quote = "|| 3000", int? line = 1, string file = Server) => new() { Kind = PackageProposalKinds.Port, Value = value, File = file, Line = line, Quote = quote, Reason = "It listens there." };

    private static PackageProposal Variable(string name, string quote, int line, string value = null, string file = Server) => new() { Kind = PackageProposalKinds.Variable, Name = name, Value = value, File = file, Line = line, Quote = quote };

    private PackageProposal Accepted(PackageProposal said)
    {
        var (proposal, refusal) = AdviceProposalCheck.Check(said, _evidence);

        refusal.ShouldBeNull();

        return proposal;
    }

    private void ShouldBeRefused(PackageProposal said, string because)
    {
        var (proposal, refusal) = AdviceProposalCheck.Check(said, _evidence);

        proposal.ShouldBeNull();
        refusal.ShouldContain(because);
    }

    [Fact]
    public void APortThatStandsWhereItIsSaidTo_IsAccepted()
        => Accepted(Port()).ShouldBe(new PackageProposal { Kind = "port", Value = "3000", File = Server, Line = 1, Quote = "|| 3000", Reason = "It listens there." });

    [Theory]
    [InlineData("command")]
    [InlineData("server")]
    [InlineData("Port")]
    [InlineData(null)]
    public void AKindThatIsNotOurs_IsRefused(string kind) => ShouldBeRefused(Port() with { Kind = kind }, "kind");

    [Theory]
    [InlineData(Server, 1, "|| 4000", "quote is not")]
    [InlineData(Server, 2, "|| 3000", "quote is not")]
    [InlineData(Server, 0, "|| 3000", "quote is not")]
    [InlineData(Server, 99, "|| 3000", "quote is not")]
    [InlineData(Server, null, "|| 3000", "quote is not")]
    [InlineData(Server, 1, " ", "missing")]
    [InlineData(Server, 1, null, "missing")]
    [InlineData("notes.txt", 1, "|| 3000", "not one you have read")]
    [InlineData("invented.js", 1, "|| 3000", "not one you have read")]
    [InlineData(null, 1, "|| 3000", "not one you have read")]
    public void AQuoteThatIsNotThere_IsRefused(string file, int? line, string quote, string because) => ShouldBeRefused(Port(quote: quote, line: line, file: file), because);

    [Theory]
    [InlineData("08080", "between 1 and")]
    [InlineData("70000", "between 1 and")]
    [InlineData("0", "between 1 and")]
    [InlineData("-1", "between 1 and")]
    [InlineData("3000; rm", "between 1 and")]
    [InlineData(null, "between 1 and")]
    [InlineData("8080", "not in the quote")]
    [InlineData("443", "not in the quote")]
    public void APortThatIsNone_OrNotInTheQuote_IsRefused(string value, string because) => ShouldBeRefused(Port(value, "PORT 08080 70000 8080a", 6), because);

    [Fact]
    public void APageToCheck_IsAcceptedAsItStandsThere() => Accepted(new PackageProposal { Kind = PackageProposalKinds.HealthPath, Value = "/healthz", File = Server, Line = 2, Quote = "app.get('/healthz', ok)" }).Value.ShouldBe("/healthz");

    [Theory]
    [InlineData("/health", 2, "'/healthz'", "not in the quote")]
    [InlineData("healthz", 2, "'/healthz'", "begins with a slash")]
    [InlineData("/../x", 7, "'/../x'", "begins with a slash")]
    [InlineData("//evil", 7, "'//evil'", "begins with a slash")]
    [InlineData("/a b", 7, "'/a b'", "begins with a slash")]
    [InlineData(null, 2, "'/healthz'", "begins with a slash")]
    public void APageThatIsNoPlainPath_OrNotInTheQuote_IsRefused(string value, int line, string quote, string because)
        => ShouldBeRefused(new PackageProposal { Kind = PackageProposalKinds.HealthPath, Value = value, File = Server, Line = line, Quote = quote }, because);

    [Theory]
    [InlineData("Dockerfile")]
    [InlineData("api/Dockerfile")]
    [InlineData("WebApiDockerfile")]
    public void ADockerfileOfThePackage_IsProvedByBeingThere(string path)
        => Accepted(new PackageProposal { Kind = PackageProposalKinds.Dockerfile, Value = path, File = "other", Line = 4, Quote = "made up" }).ShouldBe(new PackageProposal { Kind = "dockerfile", Value = path, File = path, Reason = "" });

    [Theory]
    [InlineData("web/Dockerfile")]
    [InlineData("server.js")]
    [InlineData("../Dockerfile")]
    [InlineData(null)]
    public void ADockerfileThatIsNotThere_IsRefused(string path) => ShouldBeRefused(new PackageProposal { Kind = PackageProposalKinds.Dockerfile, Value = path }, "no such Dockerfile");

    [Theory]
    [InlineData("LOG_LEVEL", "env.LOG_LEVEL || 'info'", 3, "info", false, "info")]
    [InlineData("GREETING", "env.GREETING || 'k3v9x2m7'", 5, "k3v9x2m7", false, null)]
    [InlineData("MAIL_API_KEY", "env.MAIL_API_KEY", 4, null, true, null)]
    public void AVariable_IsAccepted_WithAValueOnlyWhereThatIsHarmless(string name, string quote, int line, string value, bool isSecret, string kept)
    {
        var proposal = Accepted(Variable(name, quote, line, value));

        proposal.IsSecret.ShouldBe(isSecret);
        proposal.Value.ShouldBe(kept);
    }

    [Fact]
    public void AVariableTheModelCallsASecret_KeepsNoValue()
        => Accepted(Variable("LOG_LEVEL", "env.LOG_LEVEL || 'info'", 3, "info") with { IsSecret = true }).ShouldSatisfyAllConditions(p => p.IsSecret.ShouldBeTrue(), p => p.Value.ShouldBeNull());

    [Fact]
    public void AVariableWhoseValueWasHidden_IsASecret()
    {
        _evidence.Sent(new PackageTextContent("a.env", "GREETING=[hidden]", 1));

        Accepted(Variable("GREETING", "GREETING=[hidden]", 1, "[hidden]", "a.env")).ShouldSatisfyAllConditions(p => p.IsSecret.ShouldBeTrue(), p => p.Value.ShouldBeNull());
    }

    [Fact]
    public void ANameOfSeveralParts_IsProvedByEveryPart() => Accepted(Variable("Redis__Host", "\"Host\": \"cache\"", 3, "cache", Settings)).Value.ShouldBe("cache");

    [Theory]
    [InlineData("Cache__Host", "\"Host\": \"cache\"", 3, "name is not in")]
    [InlineData("Redis__Hos", "\"Host\": \"cache\"", 3, "name is not in")]
    [InlineData("Redis__Hosting", "\"Host\": \"cache\"", 3, "name is not in")]
    [InlineData("Redis__", "\"Host\": \"cache\"", 3, "name is not in")]
    [InlineData("Hosting", "\"Host\": \"cache\"", 3, "name is not in")]
    [InlineData("Redis:Host", "\"Host\": \"cache\"", 3, "can have")]
    [InlineData("A B", "\"Host\": \"cache\"", 3, "can have")]
    [InlineData(null, "\"Host\": \"cache\"", 3, "can have")]
    public void ANameThatOnlyLooksAlike_IsRefused(string name, string quote, int line, string because) => ShouldBeRefused(Variable(name, quote, line, file: Settings), because);

    [Fact]
    public void AValueThatIsNotInTheQuote_IsRefused() => ShouldBeRefused(Variable("LOG_LEVEL", "env.LOG_LEVEL || 'info'", 3, "debug"), "value is not");

    [Fact]
    public void WhatIsKnownAlready_IsRefused_AndSoIsTheSecondOfAKind()
    {
        AdviceProposalCheck.Check(Port(), Evidence(PackageProposalKinds.Port)).Refusal.ShouldContain("known");
        AdviceProposalCheck.Check(Variable("log_level".ToUpperInvariant(), "env.LOG_LEVEL", 3), Evidence("variable:LOG_LEVEL")).Refusal.ShouldContain("known");

        Accepted(Port());
        ShouldBeRefused(Port(), "known");

        Accepted(Variable("LOG_LEVEL", "env.LOG_LEVEL", 3));
        Accepted(Variable("GREETING", "env.GREETING", 5));
    }

    [Theory]
    [InlineData("See https://evil.example/x now", "See … now")]
    [InlineData("See www.evil.example", "See …")]
    [InlineData("javascript:alert(1)", "…")]
    [InlineData("one\ntwo\t three", "one two three")]
    [InlineData("a\u202Eb\u200Bc\u0007", "abc")]
    [InlineData(null, "")]
    public void TheReason_IsPlainTextOfOneLine_WithNothingToFollow(string said, string shown) => Accepted(Port() with { Reason = said }).Reason.ShouldBe(shown);

    [Fact]
    public void LongTexts_AreCut()
    {
        var line = "PORT=3000 " + new string('x', 500);
        var evidence = Evidence();

        evidence.Sent(new PackageTextContent("a.txt", line, 0));

        var (proposal, _) = AdviceProposalCheck.Check(Port(quote: line, file: "a.txt") with { Reason = new string('y', 500) }, evidence);

        proposal.Quote.Length.ShouldBe(200);
        proposal.Reason.Length.ShouldBe(300);
    }

    // === which files a model may be sent ===

    [Theory]
    [InlineData("Dockerfile", true)]
    [InlineData("src/WebApiDockerfile", true)]
    [InlineData("apps/api/package.json", true)]
    [InlineData("src/Shop.Api/Program.cs", true)]
    [InlineData("src/server.ts", true)]
    [InlineData("src/customers.ts", false)]
    [InlineData("data/people.json", false)]
    [InlineData("notes.txt", false)]
    [InlineData("node_modules/x/package.json", false)]
    [InlineData("../package.json.txt", false)]
    [InlineData("*", false)]
    [InlineData("*.csproj", false)]
    [InlineData("*/package.json", false)]
    [InlineData("*/x", false)]
    [InlineData("", false)]
    public void OnlyFilesOfOurOwnList_MayBeAskedFor(string path, bool may) => AdviceFiles.MayAskFor(path).ShouldBe(may);
}
