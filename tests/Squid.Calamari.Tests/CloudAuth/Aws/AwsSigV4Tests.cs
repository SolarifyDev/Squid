using System.Net.Http;
using Squid.CloudAuth.Aws;

namespace Squid.Calamari.Tests.CloudAuth.Aws;

/// <summary>The shared signer against AWS's published Signature Version 4 examples (the server and squid-calamari both sign with it).</summary>
public class AwsSigV4Tests
{
    private static readonly AwsSigningCredentials DocKey = new("AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY");

    [Fact]
    public void Sign_IamListUsers_MatchesTheAwsDocumentationExample()
    {
        // https://docs.aws.amazon.com/general/latest/gr/sigv4-create-canonical-request.html (IAM ListUsers example).
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://iam.amazonaws.com/?Action=ListUsers&Version=2010-05-08");

        new AwsSigV4(DocKey, "us-east-1", "iam").Sign(request, "", "application/x-www-form-urlencoded; charset=utf-8", new DateTimeOffset(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));

        request.Headers.GetValues("Authorization").Single().ShouldBe("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/iam/aws4_request, SignedHeaders=content-type;host;x-amz-date, Signature=5d672d79c15b13162d9279b0855cfba6789a8edb4c82c400e06b5924a6f2b5d7");
        request.Headers.GetValues("X-Amz-Date").Single().ShouldBe("20150830T123600Z");
    }

    [Fact]
    public void Sign_GetVanilla_WithoutContentType_MatchesTheAwsTestSuite()
    {
        // aws-sig-v4-test-suite "get-vanilla": GET / with only host and x-amz-date signed.
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.amazonaws.com/");

        new AwsSigV4(DocKey, "us-east-1", "service").Sign(request, "", contentType: null, new DateTimeOffset(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));

        request.Headers.GetValues("Authorization").Single().ShouldBe("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20150830/us-east-1/service/aws4_request, SignedHeaders=host;x-amz-date, Signature=5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31");
        request.Headers.Contains("X-Amz-Security-Token").ShouldBeFalse();
    }

    [Fact]
    public void Presign_S3GetObject_MatchesTheAwsDocumentationExample()
    {
        // https://docs.aws.amazon.com/AmazonS3/latest/API/sigv4-query-string-auth.html (examplebucket/test.txt, 24 hours).
        var signer = new AwsSigV4(new AwsSigningCredentials("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"), "us-east-1", "s3");

        var url = signer.Presign(new Uri("https://examplebucket.s3.amazonaws.com/test.txt"), new Dictionary<string, string>(), 86400, new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero), AwsSigV4.UnsignedPayload);

        url.ShouldBe("https://examplebucket.s3.amazonaws.com/test.txt?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request&X-Amz-Date=20130524T000000Z&X-Amz-Expires=86400&X-Amz-SignedHeaders=host&X-Amz-Signature=aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404");
    }

    [Fact]
    public void Sign_TemporaryCredentials_SendAndSignTheSessionToken()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.amazonaws.com/");

        new AwsSigV4(DocKey with { SessionToken = "session-token" }, "us-east-1", "service").Sign(request, "", contentType: null, new DateTimeOffset(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));

        request.Headers.GetValues("X-Amz-Security-Token").Single().ShouldBe("session-token");
        request.Headers.GetValues("Authorization").Single().ShouldContain("SignedHeaders=host;x-amz-date;x-amz-security-token,");
    }

    [Theory]
    [InlineData("us-east-1", "https://sts.us-east-1.amazonaws.com/")]
    [InlineData("eu-west-2", "https://sts.eu-west-2.amazonaws.com/")]
    [InlineData("ap-southeast-4", "https://sts.ap-southeast-4.amazonaws.com/")]
    [InlineData("il-central-1", "https://sts.il-central-1.amazonaws.com/")]
    [InlineData("mx-central-1", "https://sts.mx-central-1.amazonaws.com/")]
    [InlineData("cn-north-1", "https://sts.cn-north-1.amazonaws.com.cn/")]
    [InlineData("cn-northwest-1", "https://sts.cn-northwest-1.amazonaws.com.cn/")]
    [InlineData("us-gov-west-1", "https://sts.us-gov-west-1.amazonaws.com/")]
    public void Endpoints_SupportedPartitions_UseTheRegionalHostTheAwsCliUses(string region, string expected)
    {
        AwsEndpoints.IsSupported(region).ShouldBeTrue();
        AwsEndpoints.ServiceUri("sts", region).ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("us-iso-east-1")]
    [InlineData("us-isob-east-1")]
    [InlineData("eusc-de-east-1")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("US-EAST-1")]
    [InlineData("us-east-1.evil.example.com")]
    public void Endpoints_OtherPartitions_AreNotSupported(string region)
    {
        AwsEndpoints.IsSupported(region).ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => AwsEndpoints.ServiceUri("sts", region));
    }
}
