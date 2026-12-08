using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.Core.Services.Account.ApiKeys;
using Xunit;

namespace Squid.UnitTests.Authentication.ApiKey;

/// <summary>Which bearer tokens are API keys: exactly the ones in the current key format (<c>ApiKeyMaterial.IsCurrentFormat</c>), so a JWT never is.</summary>
public sealed class BearerApiKeyTests
{
    public enum Shape
    {
        Bearer,
        LowercaseScheme,
        PaddedToken,
        UppercaseScheme
    }

    [Theory]
    [InlineData(Shape.Bearer)]
    [InlineData(Shape.LowercaseScheme)]
    [InlineData(Shape.UppercaseScheme)]
    [InlineData(Shape.PaddedToken)]
    public void From_CurrentFormatKey_IsTheKey_ParsedLikeJwtBearerParsesIt(Shape shape)
    {
        var key = ApiKeyMaterial.Generate();

        BearerApiKey.From(Request(Authorization(shape, key))).ShouldBe(key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer ")]
    [InlineData("Bearer header.payload.signature")]   // JWT-shaped
    [InlineData("Bearer API-SHORT")]                  // a legacy-length key stays as it was: JwtBearer's, a 401
    [InlineData("Basic dXNlcjpwYXNz")]
    public void From_AnythingElse_IsNotAnApiKey(string authorization)
    {
        BearerApiKey.From(Request(authorization)).ShouldBeNull();
    }

    [Fact]
    public void From_KeyWithoutTheBearerScheme_IsNotAnApiKey()
    {
        BearerApiKey.From(Request(ApiKeyMaterial.Generate())).ShouldBeNull();
    }

    [Fact]
    public void From_KeyOneCharacterTooLong_IsNotAnApiKey()
    {
        BearerApiKey.From(Request($"Bearer {ApiKeyMaterial.Generate()}A")).ShouldBeNull();
    }

    [Fact]
    public async Task JwtBearerHook_ApiKey_EndsJwtBearerWithNoResult()
    {
        var context = MessageReceived($"Bearer {ApiKeyMaterial.Generate()}");

        await BearerApiKey.LeaveApiKeysToTheApiKeyScheme(context);

        context.Result.ShouldNotBeNull();
        context.Result.None.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Bearer header.payload.signature")]
    [InlineData(null)]
    public async Task JwtBearerHook_AnythingElse_LeavesJwtBearerToValidate(string authorization)
    {
        var context = MessageReceived(authorization);

        await BearerApiKey.LeaveApiKeysToTheApiKeyScheme(context);

        context.Result.ShouldBeNull();
    }

    private static string Authorization(Shape shape, string key) => shape switch
    {
        Shape.LowercaseScheme => $"bearer {key}",
        Shape.UppercaseScheme => $"BEARER {key}",
        Shape.PaddedToken => $"Bearer   {key}  ",
        _ => $"Bearer {key}"
    };

    private static HttpRequest Request(string authorization)
    {
        var context = new DefaultHttpContext();

        if (authorization != null) context.Request.Headers.Authorization = authorization;

        return context.Request;
    }

    private static MessageReceivedContext MessageReceived(string authorization) => new(Request(authorization).HttpContext, new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler)), new JwtBearerOptions());
}
