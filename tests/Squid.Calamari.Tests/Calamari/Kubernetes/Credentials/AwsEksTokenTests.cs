using System.Security.Cryptography;
using System.Text;
using System.Web;
using Squid.Calamari.Kubernetes.Credentials.Providers.AwsEks;
using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

public class AwsEksTokenTests
{
    private const string Secret = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";

    // Captured from the real AWS CLI (aws-cli/2.7.19): `aws eks get-token --cluster-name prod --region <region>` with
    // AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY (/ AWS_SESSION_TOKEN) set as below; the signing time is the X-Amz-Date
    // inside each token. Signing is local, so the same inputs at the same second must give the same token, byte for byte.
    [Theory]
    [InlineData("us-east-1", "AKIDEXAMPLE", null, "2026-11-29T12:06:18Z", "2026-11-29T12:20:18Z", "k8s-aws-v1.aHR0cHM6Ly9zdHMudXMtZWFzdC0xLmFtYXpvbmF3cy5jb20vP0FjdGlvbj1HZXRDYWxsZXJJZGVudGl0eSZWZXJzaW9uPTIwMTEtMDYtMTUmWC1BbXotQWxnb3JpdGhtPUFXUzQtSE1BQy1TSEEyNTYmWC1BbXotQ3JlZGVudGlhbD1BS0lERVhBTVBMRSUyRjIwMjYxMTI5JTJGdXMtZWFzdC0xJTJGc3RzJTJGYXdzNF9yZXF1ZXN0JlgtQW16LURhdGU9MjAyNjExMjlUMTIwNjE4WiZYLUFtei1FeHBpcmVzPTYwJlgtQW16LVNpZ25lZEhlYWRlcnM9aG9zdCUzQngtazhzLWF3cy1pZCZYLUFtei1TaWduYXR1cmU9MzcxZWIxYmJiNGFmMDVhNTRlOWRiYjRmMTA0NzQzYTAzNWZlYjBhMzczNzRlMjhkNDRmOGZmMmVlM2U4ZGJhOQ")]
    [InlineData("cn-north-1", "AKIDEXAMPLE", null, "2026-11-29T12:06:18Z", "2026-11-29T12:20:18Z", "k8s-aws-v1.aHR0cHM6Ly9zdHMuY24tbm9ydGgtMS5hbWF6b25hd3MuY29tLmNuLz9BY3Rpb249R2V0Q2FsbGVySWRlbnRpdHkmVmVyc2lvbj0yMDExLTA2LTE1JlgtQW16LUFsZ29yaXRobT1BV1M0LUhNQUMtU0hBMjU2JlgtQW16LUNyZWRlbnRpYWw9QUtJREVYQU1QTEUlMkYyMDI2MTEyOSUyRmNuLW5vcnRoLTElMkZzdHMlMkZhd3M0X3JlcXVlc3QmWC1BbXotRGF0ZT0yMDI2MTEyOVQxMjA2MThaJlgtQW16LUV4cGlyZXM9NjAmWC1BbXotU2lnbmVkSGVhZGVycz1ob3N0JTNCeC1rOHMtYXdzLWlkJlgtQW16LVNpZ25hdHVyZT0yN2JkYzg4M2ZhMGMxZTNhODg0NjJiODQzYTU1NzI3NDBiM2FlMzFhYjM2ZmY4NzZiMWRmZjhhOTUyMTVhOWU2")]
    [InlineData("us-gov-west-1", "AKIDEXAMPLE", null, "2026-11-29T12:06:20Z", "2026-11-29T12:20:20Z", "k8s-aws-v1.aHR0cHM6Ly9zdHMudXMtZ292LXdlc3QtMS5hbWF6b25hd3MuY29tLz9BY3Rpb249R2V0Q2FsbGVySWRlbnRpdHkmVmVyc2lvbj0yMDExLTA2LTE1JlgtQW16LUFsZ29yaXRobT1BV1M0LUhNQUMtU0hBMjU2JlgtQW16LUNyZWRlbnRpYWw9QUtJREVYQU1QTEUlMkYyMDI2MTEyOSUyRnVzLWdvdi13ZXN0LTElMkZzdHMlMkZhd3M0X3JlcXVlc3QmWC1BbXotRGF0ZT0yMDI2MTEyOVQxMjA2MjBaJlgtQW16LUV4cGlyZXM9NjAmWC1BbXotU2lnbmVkSGVhZGVycz1ob3N0JTNCeC1rOHMtYXdzLWlkJlgtQW16LVNpZ25hdHVyZT1jOGFhNzc4NjJhYThjODIxZjFiOTRmMzdlZTI4MThjYzEzZGYzYzMwMDQzZmVmYzAzYThiYTFiZDZmZDYxMDBi")]
    [InlineData("eu-west-2", "AKIDEXAMPLE", null, "2026-11-29T12:06:20Z", "2026-11-29T12:20:20Z", "k8s-aws-v1.aHR0cHM6Ly9zdHMuZXUtd2VzdC0yLmFtYXpvbmF3cy5jb20vP0FjdGlvbj1HZXRDYWxsZXJJZGVudGl0eSZWZXJzaW9uPTIwMTEtMDYtMTUmWC1BbXotQWxnb3JpdGhtPUFXUzQtSE1BQy1TSEEyNTYmWC1BbXotQ3JlZGVudGlhbD1BS0lERVhBTVBMRSUyRjIwMjYxMTI5JTJGZXUtd2VzdC0yJTJGc3RzJTJGYXdzNF9yZXF1ZXN0JlgtQW16LURhdGU9MjAyNjExMjlUMTIwNjIwWiZYLUFtei1FeHBpcmVzPTYwJlgtQW16LVNpZ25lZEhlYWRlcnM9aG9zdCUzQngtazhzLWF3cy1pZCZYLUFtei1TaWduYXR1cmU9NGVhMGU4NTViNzU0ZTYyYjJjZmIyOWU4OTczODE0ZTEwOWNiZjk5Y2UwMGQzNjNjZjgwOWM4ZmZlMjkwNjNhOQ")]
    [InlineData("us-east-1", "ASIDEXAMPLE", "FQoGZXIvYXdzE//session+token/=", "2026-11-29T12:06:21Z", "2026-11-29T12:20:21Z", "k8s-aws-v1.aHR0cHM6Ly9zdHMudXMtZWFzdC0xLmFtYXpvbmF3cy5jb20vP0FjdGlvbj1HZXRDYWxsZXJJZGVudGl0eSZWZXJzaW9uPTIwMTEtMDYtMTUmWC1BbXotQWxnb3JpdGhtPUFXUzQtSE1BQy1TSEEyNTYmWC1BbXotQ3JlZGVudGlhbD1BU0lERVhBTVBMRSUyRjIwMjYxMTI5JTJGdXMtZWFzdC0xJTJGc3RzJTJGYXdzNF9yZXF1ZXN0JlgtQW16LURhdGU9MjAyNjExMjlUMTIwNjIxWiZYLUFtei1FeHBpcmVzPTYwJlgtQW16LVNpZ25lZEhlYWRlcnM9aG9zdCUzQngtazhzLWF3cy1pZCZYLUFtei1TZWN1cml0eS1Ub2tlbj1GUW9HWlhJdllYZHpFJTJGJTJGc2Vzc2lvbiUyQnRva2VuJTJGJTNEJlgtQW16LVNpZ25hdHVyZT01MTdkYTMwOGI2ZWQ3YWY0Y2U2YjRmMGQ3NjQyNWFjMjhlNDA3Mjg4OTM2M2VhYmEwMDFmNmZiNjc0MGU5ZGFj")]
    public void Create_IsByteIdenticalToAwsEksGetToken(string region, string accessKey, string sessionToken, string signedAt, string expiresAt, string expected)
    {
        var credential = AwsEksToken.Create(new AwsSigningCredentials(accessKey, Secret, sessionToken), "prod", region, DateTimeOffset.Parse(signedAt));

        credential.Token.ShouldBe(expected);
        credential.ExpiresAt.ShouldBe(DateTimeOffset.Parse(expiresAt));
    }

    [Fact]
    public void Token_IsAPresignedGetCallerIdentity_BoundToTheCluster_AndVerifiesWithTheSecret()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

        var url = Decode(AwsEksToken.Create(new AwsSigningCredentials("AKIAEXAMPLE", Secret), "my-cluster", "eu-west-1", now).Token);
        var query = HttpUtility.ParseQueryString(url.Query);

        url.Host.ShouldBe("sts.eu-west-1.amazonaws.com");
        query["Action"].ShouldBe("GetCallerIdentity");
        query["Version"].ShouldBe("2011-06-15");
        query["X-Amz-Expires"].ShouldBe("60");
        query["X-Amz-SignedHeaders"].ShouldBe("host;x-k8s-aws-id");
        query["X-Amz-Credential"].ShouldBe("AKIAEXAMPLE/20261129/eu-west-1/sts/aws4_request");
        query["X-Amz-Security-Token"].ShouldBeNull();
        query["X-Amz-Signature"].ShouldBe(IndependentSignature(url, "my-cluster", Secret, "eu-west-1"));
        query["X-Amz-Signature"].ShouldNotBe(IndependentSignature(url, "other-cluster", Secret, "eu-west-1"), "the signature must bind the token to its cluster");
    }

    [Theory]
    [InlineData("a", "YQ")]
    [InlineData("ab", "YWI")]
    [InlineData("??>", "Pz8-")]
    [InlineData("???", "Pz8_")]
    public void Base64Url_HasNoPadding_AndUsesTheUrlAlphabet(string value, string expected)
    {
        AwsEksToken.Base64UrlWithoutPadding(value).ShouldBe(expected);
    }

    internal static Uri Decode(string token)
    {
        token.ShouldStartWith("k8s-aws-v1.");

        var payload = token["k8s-aws-v1.".Length..].Replace('-', '+').Replace('_', '/');

        return new Uri(Encoding.UTF8.GetString(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '='))));
    }

    /// <summary>What STS computes for the URL, written out from the SigV4 spec without the production signer.</summary>
    internal static string IndependentSignature(Uri url, string clusterName, string secret, string region)
    {
        var pairs = url.Query.TrimStart('?').Split('&').Where(p => !p.StartsWith("X-Amz-Signature=")).OrderBy(p => p.Split('=')[0], StringComparer.Ordinal);
        var date = HttpUtility.ParseQueryString(url.Query)["X-Amz-Date"];
        var canonical = $"GET\n/\n{string.Join("&", pairs)}\nhost:{url.Host}\nx-k8s-aws-id:{clusterName}\n\nhost;x-k8s-aws-id\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        var toSign = $"AWS4-HMAC-SHA256\n{date}\n{date[..8]}/{region}/sts/aws4_request\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";

        var key = Encoding.UTF8.GetBytes("AWS4" + secret);
        foreach (var part in new[] { date[..8], region, "sts", "aws4_request" }) key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));

        return Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
