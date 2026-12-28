using Squid.Core.Services.Git;

namespace Squid.UnitTests.Services.Git;

/// <summary>The two lists: what an app is published without, and what nobody is shown. A name added to the second must not take a file away from an app.</summary>
public class GitSecretFilesTests
{
    [Theory]
    [InlineData(".env", true, true)]
    [InlineData("app/server.key", true, true)]
    [InlineData(".ssh/config", true, true)]
    [InlineData("id_rsa.pub", true, true)]
    [InlineData("cert.pfx", false, true)]
    [InlineData("src/id_generator.py", false, true)]
    [InlineData("config/prod.env", false, true)]
    [InlineData("secrets.json", false, true)]
    [InlineData("db/seed.sql", false, true)]
    [InlineData("my-secrets.yaml", false, true)]
    [InlineData("secrets/app.conf", false, true)]
    [InlineData("env.local", false, true)]
    [InlineData(".docker/config.json", false, true)]
    [InlineData(".docker/Dockerfile", false, false)]
    [InlineData(".env.example", false, false)]
    [InlineData("src/app.js", false, false)]
    public void OnlyWhatNobodyIsShown_GotLonger(string path, bool leftOut, bool notShown)
    {
        GitSecretFiles.Matches(path).ShouldBe(leftOut);
        GitSecretFiles.MayHoldSecret(path).ShouldBe(notShown);
    }
}
