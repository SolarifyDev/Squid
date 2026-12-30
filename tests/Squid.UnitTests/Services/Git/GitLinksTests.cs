using Squid.Core.Services.Git;

namespace Squid.UnitTests.Services.Git;

public class GitLinksTests
{
    [Theory]
    [InlineData("link", "a.txt", true)]
    [InlineData("link", "./deep//a.txt", true)]
    [InlineData("link", ".", true)]
    [InlineData("link", "..a/b..", true)]
    [InlineData("deep/link", "../a.txt", true)]
    [InlineData("deep/link", "..", true)]
    [InlineData("deep/er/link", ".././../a.txt", true)]
    [InlineData("link", "..", false)]
    [InlineData("link", "../a.txt", false)]
    [InlineData("deep/link", "../../a.txt", false)]
    [InlineData("deep/link", ".//..//../a.txt", false)]
    [InlineData("link", "/etc/passwd", false)]
    [InlineData("link", "deep/../../a.txt", false)]
    [InlineData("link", "deep/up/../../a.txt", false)]   // "deep/up" may be a link to the top
    [InlineData("link", "", false)]
    [InlineData("link", null, false)]
    public void ALink_StaysInside_WhateverTheOtherLinksAre(string path, string target, bool expected) => GitLinks.StaysInside(path, target).ShouldBe(expected);
}
