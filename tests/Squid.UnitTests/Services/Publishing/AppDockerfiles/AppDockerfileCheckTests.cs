using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.AppDockerfiles;

public class AppDockerfileCheckTests
{
    private const string Start = "CMD [\"node\",\"server.js\"]\n";

    private static AppDockerfile Check(string text) => new AppDockerfileCheck().Check(text);

    // One line in a Dockerfile that is fine without it.
    private static AppDockerfile With(string line) => Check($"FROM node:24-alpine\n{line}\n{Start}");

    private static void ShouldBeRefused(AppDockerfile dockerfile, int? line, string problem)
    {
        dockerfile.Problems.ShouldContain(p => p.Line == line && p.Problem.Contains(problem), $"found: {string.Join(" | ", dockerfile.Problems)}");
        dockerfile.Problems.ShouldAllBe(p => p.Instead.Length > 0);
    }

    [Fact]
    public void AnOrdinaryDockerfile_IsTaken()
    {
        var dockerfile = Check("""
            # The app
            ARG WHEN=now
            FROM --platform=linux/amd64 node:24-alpine AS build
            WORKDIR /app
            COPY --chown=node:node --chmod=755 --link package.json package-lock.json ./
            RUN --mount=type=cache,target=/root/.npm npm ci \
                # what this is for

                && npm run build
            ENV NODE_ENV=production PORT=3000
            FROM build AS checked
            FROM registry.example.org:5000/base/node@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
            copy --from=build /app/dist /app
            COPY --from=0 /app/a /app/a
            COPY --from=ghcr.io/astral-sh/uv:0.9.2 /uv /bin/uv
            VOLUME /data
            USER 1000
            STOPSIGNAL SIGTERM
            LABEL about="My \"shop\", 商店 🛒"
            EXPOSE 3000/tcp 53/udp
            HEALTHCHECK --interval=5s --timeout=3s --start-period=10s --start-interval=1s --retries=3 CMD wget -q localhost:3000
            ENTRYPOINT ["node"]
            CMD ["server.js"]
            """);

        dockerfile.Problems.ShouldBeEmpty();
        dockerfile.Ports.ShouldBe([3000]);
        dockerfile.StartsAsItsImageDoes.ShouldBeFalse();
    }

    // What Squid writes itself has to pass the rules it asks others to keep.
    [Fact]
    public void WhatSquidWrites_IsTaken()
    {
        foreach (var kind in Enum.GetValues<BuildKind>())
            foreach (var manager in Enum.GetValues<BuildPackageManager>())
                Check(BuildDockerfile.Write(new BuildChoices { Kind = kind, PackageManager = manager, HasBuildScript = true, HasLockFile = true })).Problems.ShouldBeEmpty();
    }

    [Fact]
    public void LineEndsAndAMarkAtTheStart_DoNotChangeTheText()
    {
        var plain = Check($"FROM node:24\n{Start}");
        var windows = Check($"\uFEFFFROM node:24\r\n{Start.Replace("\n", "\r\n")}");

        windows.Text.ShouldBe(plain.Text);
        windows.Sha256.ShouldBe(plain.Sha256);
        plain.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plain.Text))).ToLowerInvariant());
        windows.Problems.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("# syntax=docker/dockerfile:1")]
    [InlineData("#syntax = docker/dockerfile:1")]
    [InlineData("  # SYNTAX=someone/builder")]
    [InlineData("# escape=`")]
    [InlineData("# check=skip=all")]
    [InlineData("# a comment first\n# syntax=someone/builder")]
    public void AnOrderToDockerInAComment_IsRefused(string head) => ShouldBeRefused(Check($"{head}\nFROM node:24\n{Start}"), head.Split('\n').Length, "order to Docker");

    [Theory]
    [InlineData("// syntax=someone/builder")]
    [InlineData("{ \"syntax\": \"someone/builder\" }")]
    [InlineData("#!/usr/bin/env docker\n// syntax=someone/builder")]
    public void AnOrderToDockerWrittenAnotherWay_IsRefused(string head) => ShouldBeRefused(Check($"{head}\nFROM node:24\n{Start}"), head.Split('\n').Length, "does not begin with an instruction");

    [Fact]
    public void SuchACommentLaterOn_IsOnlyAComment() => With("# syntax=docker/dockerfile:1").Problems.ShouldBeEmpty();

    [Theory]
    [InlineData("ADD . .", "ADD cannot")]
    [InlineData("add https://example.org/x /x", "ADD cannot")]
    [InlineData("ONBUILD RUN x", "ONBUILD cannot")]
    [InlineData("MAINTAINER me", "MAINTAINER cannot")]
    [InlineData("SHELL [\"/bin/bash\",\"-c\"]", "SHELL cannot")]
    [InlineData("INCLUDE other", "does not begin with an instruction")]
    [InlineData("&& npm run build", "does not begin with an instruction")]
    [InlineData("A\\\nDD . .", "ADD cannot")]
    [InlineData("AD\\  \n# between\n\nD . .", "ADD cannot")]
    [InlineData("\t ADD . .", "ADD cannot")]
    public void AnInstructionThatIsNotAllowed_IsRefused(string line, string problem) => ShouldBeRefused(With(line), 2, problem);

    [Theory]
    [InlineData("RUN <<EOF\nnpm ci\nEOF")]
    [InlineData("RUN sh <<-'END'\nnpm ci\nEND")]
    [InlineData("COPY <<x.conf /etc/x.conf\nhello\nx.conf")]
    public void TextUpToAnEndMark_IsRefused(string lines) => ShouldBeRefused(With(lines), 2, "end mark");

    [Fact]
    public void TwoBackslashesAtTheEnd_AreRefused() => ShouldBeRefused(With("RUN echo a \\\\\nADD . ."), 2, "two backslashes");

    [Theory]
    [InlineData("FROM node")]
    [InlineData("FROM node:latest")]
    [InlineData("FROM node:LATEST")]
    [InlineData("FROM library/node")]
    [InlineData("FROM localhost:5000/node")]
    [InlineData("FROM $IMAGE")]
    [InlineData("FROM node:${VERSION}")]
    [InlineData("FROM \"node:24\"")]
    [InlineData("FROM build")]
    [InlineData("FROM node@sha256:12")]
    public void AnImageWithoutAVersion_IsRefused(string from) => ShouldBeRefused(Check($"ARG IMAGE=node:24\n{from}\nCMD [\"x\"]\n"), 2, "which version");

    [Theory]
    [InlineData("FROM")]
    [InlineData("FROM node:24 build")]
    [InlineData("FROM node:24 AS")]
    [InlineData("FROM node:24 AS $NAME")]
    [InlineData("FROM node:24 AS scratch")]
    [InlineData("FROM node:24 AS build more")]
    public void AFromThatIsNotWrittenRight_IsRefused(string from) => ShouldBeRefused(Check($"{from}\n{Start}"), 1, "not written as Docker expects");

    [Theory]
    [InlineData("alpine")]
    [InlineData("alpine:latest")]
    [InlineData("$STAGE")]
    [InlineData("web")]
    [InlineData("later")]
    [InlineData("1")]
    [InlineData("7")]
    [InlineData("")]
    public void CopyFromSomethingWithoutAVersion_IsRefused(string from)
    {
        ShouldBeRefused(Check($"FROM node:24 AS build\nFROM node:24 AS web\nCOPY --from={from} /a /a\n{Start}FROM node:24 AS later\n{Start}"), 3, "COPY --from");
    }

    [Fact]
    public void CopyFromWithNothingBehindIt_IsRefused() => ShouldBeRefused(With("COPY --from /a /a"), 2, "COPY --from");

    [Fact]
    public void StagesAreFoundWhateverTheirLetters() => Check($"FROM node:24 AS Build\nFROM bUILD\nCOPY --from=BUILD /a /a\n{Start}").Problems.ShouldBeEmpty();

    public static TheoryData<string, string> FlagsOfOthers()
    {
        var all = AppDockerfileRules.Flags.Values.SelectMany(f => f).Concat(["network", "security", "device", "parents", "exclude", "keep-git-dir", "checksum", "unpack", "unknown", ""]).Distinct().ToList();
        var data = new TheoryData<string, string>();

        foreach (var (name, allowed) in AppDockerfileRules.Flags)
            foreach (var flag in all.Except(allowed)) data.Add(name, flag);

        return data;
    }

    [Theory]
    [MemberData(nameof(FlagsOfOthers))]
    public void EveryFlagThatIsNotListedForItsInstruction_IsRefused(string instruction, string flag)
    {
        ShouldBeRefused(Check($"FROM node:24 AS a\n{instruction} --{flag}=x node:24\n{Start}"), 2, $"{instruction} has an option");
        ShouldBeRefused(Check($"FROM node:24 AS a\n{instruction.ToLowerInvariant()} \\\n  --{flag} node:24\n{Start}"), 2, $"{instruction} has an option");
    }

    [Fact]
    public void TheListedFlags_ArePinned()
    {
        AppDockerfileRules.Flags.Where(f => f.Value.Length > 0).Select(f => $"{f.Key}: {string.Join(' ', f.Value)}").ShouldBe(["FROM: platform", "COPY: from chown chmod link", "RUN: mount", "HEALTHCHECK: interval timeout start-period start-interval retries"]);
    }

    [Theory]
    [InlineData("RUN --mo\"unt\"=type=secret,id=x cat /run/secrets/x")]
    [InlineData("RUN --mo\\unt=type=secret,id=x cat /run/secrets/x")]
    [InlineData("RUN --mount='type=cache',target=/x true")]
    [InlineData("RUN --MOUNT=type=cache,target=/x true")]
    [InlineData("COPY --link --fr\"om\"=alpine /a /a")]
    public void AFlagWrittenInAnotherWay_IsRefused(string line) => ShouldBeRefused(With(line), 2, "has an option");

    [Theory]
    [InlineData("--mount=type=secret,id=x")]
    [InlineData("--mount=type=ssh")]
    [InlineData("--mount=type=bind,target=/x")]
    [InlineData("--mount=type=tmpfs,target=/x")]
    [InlineData("--mount=target=/x")]
    [InlineData("--mount=type=$KIND,target=/x")]
    [InlineData("--mount=type=cache,type=bind,target=/x")]
    [InlineData("--mount=type=cache,TYPE=bind,target=/x")]
    [InlineData("--mount=type=cache,from=alpine,target=/x")]
    [InlineData("--mount=type=cache,source=/etc,target=/x")]
    [InlineData("--mount")]
    [InlineData("--mount=type=cache,target=/a --mount=type=secret,id=x")]
    public void AMountThatIsNoCache_IsRefused(string mount) => ShouldBeRefused(With($"RUN {mount} true"), 2, "other than a cache");

    [Theory]
    [InlineData("$BUILDPLATFORM")]
    [InlineData("${TARGETPLATFORM}")]
    [InlineData("linux")]
    [InlineData("")]
    public void APlatformThatIsNotWrittenOut_IsRefused(string platform) => ShouldBeRefused(Check($"FROM --platform={platform} node:24\n{Start}"), 1, "platform");

    [Theory]
    [InlineData("RUN echo a\u200Bb")]
    [InlineData("RUN echo \u202Eabc")]
    [InlineData("RUN echo\u00A0abc")]
    [InlineData("RUN echo a\u2028ADD . .")]
    [InlineData("RUN echo a\rADD . .")]
    [InlineData("RUN echo \u0007")]
    [InlineData("RUN echo \0")]
    [InlineData("RUN echo \u000Babc")]
    [InlineData("RUN echo \uE000")]
    [InlineData("RUN echo \U000E0041")]
    [InlineData("# a comment \u202E")]
    public void ACharacterNobodySees_IsRefused(string line) => ShouldBeRefused(With(line), 2, "cannot be seen");

    // Half a character. An attribute cannot hold one.
    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDED2)]
    public void HalfACharacter_IsRefused(int half) => ShouldBeRefused(With($"RUN echo {(char)half}"), 2, "cannot be seen");

    [Fact]
    public void SixteenKilobytes_AreTaken_AndOneByteMoreIsNot()
    {
        var head = $"FROM node:24\n{Start}#";
        var full = head + new string('x', AppDockerfileRules.MaxBytes - head.Length - 3) + "商";

        Encoding.UTF8.GetByteCount(full).ShouldBe(16 * 1024);
        Check(full).Problems.ShouldBeEmpty();
        ShouldBeRefused(Check(full + "x"), null, "longer than 16 KB");
    }

    // A pattern that took long would end in an error instead of an answer.
    [Theory]
    [InlineData("a")]
    [InlineData("://")]
    [InlineData("://a:")]
    [InlineData("A=\"")]
    [InlineData("${A:-")]
    [InlineData("--password ")]
    [InlineData("sk-")]
    [InlineData("/a")]
    [InlineData("a=a ")]
    public void ALongTextOfOneThing_IsAnsweredAtOnce(string part)
    {
        var lines = string.Concat(Enumerable.Repeat(part, 16000 / part.Length));

        Should.NotThrow(() => { With($"RUN {lines}"); With($"ENV API_KEY={lines}"); Check($"FROM {lines}\n"); });
    }

    [Theory]
    [InlineData(null, "empty")]
    [InlineData(" \n\t\n", "empty")]
    [InlineData("# only a comment\n", "no FROM")]
    [InlineData("ARG A=b\n", "no FROM")]
    public void WithoutAnImage_ItIsRefused(string text, string problem) => ShouldBeRefused(Check(text), null, problem);

    [Fact]
    public void AnInstructionBeforeTheFirstFrom_IsRefused() => ShouldBeRefused(Check($"ARG A=b\nRUN x\nFROM node:24\n{Start}"), 2, "before the first FROM");

    // An image can bring its command; nothing at all cannot.
    [Theory]
    [InlineData("FROM caddy:2\nCOPY . /srv\n", true, false)]
    [InlineData("FROM caddy:2\nCMD []\n", true, false)]
    [InlineData("FROM node:24 AS a\nCMD x\nFROM a\n", false, false)]
    [InlineData("FROM node:24 AS a\nCMD x\nFROM caddy:2\n", true, false)]
    [InlineData("FROM caddy:2\nENTRYPOINT [\"x\"]\n", false, false)]
    [InlineData("FROM scratch\nCOPY x /x\n", true, true)]
    [InlineData("FROM scratch AS a\nFROM a\nCMD [ ]\n", true, true)]
    [InlineData("FROM scratch\nCOPY x /x\nCMD [\"/x\"]\n", false, false)]
    public void WhatStartsTheApp_IsTheLastStagesOwnOrItsImages(string text, bool image, bool refused)
    {
        var dockerfile = Check(text);

        dockerfile.StartsAsItsImageDoes.ShouldBe(image);
        dockerfile.Problems.Select(p => p.Problem).ShouldBe(refused ? new[] { "Nothing says how the app starts." } : []);
    }

    [Theory]
    [InlineData("FROM node:24\nEXPOSE 3000 9229/tcp 53/udp $PORT 99999\nexpose 3000 8000-8010\n", new[] { 3000, 9229, 8000 })]
    [InlineData("FROM node:24 AS a\nEXPOSE 1000\nFROM node:24\nEXPOSE 2000\n", new[] { 2000 })]
    [InlineData("FROM node:24 AS a\nEXPOSE 1000\nFROM a\nEXPOSE 2000\n", new[] { 1000, 2000 })]
    [InlineData("FROM node:24\n", new int[0])]
    public void Ports_AreThoseOfTheImageThatRuns(string text, int[] ports) => Check(text + Start).Ports.ShouldBe(ports);

    [Fact]
    public void EveryProblemIsToldAtOnce_InOrder_AndTenAtMost()
    {
        var dockerfile = Check("FROM node\nADD a b\nRUN --network=host x\n" + string.Concat(Enumerable.Repeat("ADD a b\n", 20)));

        dockerfile.Problems.Count.ShouldBe(10);
        dockerfile.Problems.Select(p => p.Line).ShouldBe(Enumerable.Range(1, 10).Select(i => (int?)i));
    }
}
