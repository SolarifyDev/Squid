using System.Text.Json;
using Squid.CloudAuth.Google;

namespace Squid.Calamari.Tests.CloudAuth.Google;

/// <summary>
/// Reading a Google Cloud credential JSON file, and which keys squid-calamari signs with natively: a service account key of
/// Google's own cloud. Workload identity federation, user credentials, another universe or a token endpoint outside Google
/// are left to gcloud.
/// </summary>
public class GoogleServiceAccountKeyTests
{
    private static string Key(Action<Dictionary<string, object>> change = null)
    {
        var key = new Dictionary<string, object> { ["type"] = "service_account", ["project_id"] = "p", ["private_key_id"] = "kid", ["private_key"] = "-----BEGIN PRIVATE KEY-----\nX\n-----END PRIVATE KEY-----\n", ["client_email"] = "sa@p.iam.gserviceaccount.com", ["token_uri"] = "https://oauth2.googleapis.com/token", ["universe_domain"] = "googleapis.com" };

        change?.Invoke(key);

        return JsonSerializer.Serialize(key);
    }

    [Fact]
    public void Read_TakesEveryFieldSigningNeeds()
    {
        var key = GoogleServiceAccountKey.Read(Key());

        key.ShouldBe(new GoogleServiceAccountKey("service_account", "sa@p.iam.gserviceaccount.com", "-----BEGIN PRIVATE KEY-----\nX\n-----END PRIVATE KEY-----\n", "kid", "https://oauth2.googleapis.com/token", "googleapis.com"));
        key.IsServiceAccount.ShouldBeTrue();
        key.IsGoogleServiceAccount.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"service_account\"")]
    public void Read_NotAJsonObject_IsNull(string json)
    {
        GoogleServiceAccountKey.Read(json).ShouldBeNull();
    }

    [Fact]
    public void Read_NonStringFields_AreNull()
    {
        var key = GoogleServiceAccountKey.Read("""{"type":"service_account","client_email":5,"private_key":["x"],"token_uri":null}""");

        key.ClientEmail.ShouldBeNull();
        key.PrivateKey.ShouldBeNull();
        key.TokenUri.ShouldBeNull();
        key.IsServiceAccount.ShouldBeFalse();
    }

    public static IEnumerable<object[]> Kinds() => new[]
    {
        new object[] { "service account key", Key(), true },
        new object[] { "no token_uri (Google's default)", Key(k => k.Remove("token_uri")), true },
        new object[] { "no universe_domain (googleapis.com)", Key(k => k.Remove("universe_domain")), true },
        new object[] { "no private_key_id", Key(k => k.Remove("private_key_id")), true },
        new object[] { "regional token endpoint", Key(k => k["token_uri"] = "https://oauth2.europe-west3.rep.googleapis.com/token"), true },
        new object[] { "workload identity federation", Key(k => k["type"] = "external_account"), false },
        new object[] { "user credentials", Key(k => k["type"] = "authorized_user"), false },
        new object[] { "impersonated service account", Key(k => k["type"] = "impersonated_service_account"), false },
        new object[] { "no type", Key(k => k.Remove("type")), false },
        new object[] { "no client_email", Key(k => k.Remove("client_email")), false },
        new object[] { "empty private_key", Key(k => k["private_key"] = ""), false },
        new object[] { "token endpoint outside Google", Key(k => k["token_uri"] = "https://oauth2.example.com/token"), false },
        new object[] { "plain http token endpoint", Key(k => k["token_uri"] = "http://oauth2.googleapis.com/token"), false },
        new object[] { "legacy accounts.google.com endpoint", Key(k => k["token_uri"] = "https://accounts.google.com/o/oauth2/token"), false },
        new object[] { "another universe", Key(k => k["universe_domain"] = "s3nsapis.fr"), false }
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void IsGoogleServiceAccount_OnlyForAServiceAccountKeyOfGooglesOwnCloud(string kind, string json, bool expected)
    {
        GoogleServiceAccountKey.Read(json).IsGoogleServiceAccount.ShouldBe(expected, kind);
    }

    [Theory]
    [InlineData("https://oauth2.googleapis.com/token", true)]
    [InlineData("https://OAUTH2.GOOGLEAPIS.COM/token", true)]
    [InlineData("http://oauth2.googleapis.com/token", false)]
    [InlineData("https://googleapis.com.example.com/token", false)]
    [InlineData("https://evilgoogleapis.com/token", false)]
    [InlineData("oauth2.googleapis.com/token", false)]
    [InlineData(null, false)]
    public void IsGoogleTokenUri_OnlyHttpsOnGooglesHosts(string uri, bool expected)
    {
        GoogleEndpoints.IsGoogleTokenUri(uri).ShouldBe(expected);
    }

    [Fact]
    public void Endpoints_AreGooglesPublicOnes()
    {
        GoogleEndpoints.DefaultTokenUri.ShouldBe("https://oauth2.googleapis.com/token");
        GoogleEndpoints.ContainerApi.ShouldBe("https://container.googleapis.com/");
        GoogleEndpoints.DefaultUniverseDomain.ShouldBe("googleapis.com");
    }
}
