using System.Linq;
using System.Text.Json;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Exceptions;

namespace Squid.UnitTests.Assistant;

public class AssistantToolArgumentsTests
{
    [Theory]
    [InlineData("{\"spaceId\":99,\"keyword\":\"a\"}")]
    [InlineData("{\"SpaceId\":99,\"keyword\":\"a\"}")]
    [InlineData("{\"SPACEID\":\"99\",\"keyword\":\"a\"}")]
    [InlineData("{\"keyword\":\"a\"}")]
    public void TheSpace_IsTheCalls_WhateverTheModelWrote(string json)
    {
        var arguments = AssistantToolArguments.Of("squid_list_projects", json, 3);

        arguments["spaceId"].GetInt32().ShouldBe(3);
        arguments.Keys.Count(k => string.Equals(k, "spaceId", StringComparison.OrdinalIgnoreCase)).ShouldBe(1);
        arguments["keyword"].GetString().ShouldBe("a");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoArguments_AreJustTheSpace(string json)
    {
        var arguments = AssistantToolArguments.Of("squid_get_context", json, 3);

        arguments.Keys.ShouldBe(["spaceId"]);
    }

    [Fact]
    public void ASpaceInsideAnotherArgument_IsLeftAlone_TheInvokerAssignsTheMessagesSpaceFromTheTopLevelOne()
    {
        var arguments = AssistantToolArguments.Of("squid_call_read", "{\"operationId\":\"x\",\"query\":{\"spaceId\":99}}", 3);

        arguments["query"].GetProperty("spaceId").GetInt32().ShouldBe(99);
        arguments["spaceId"].GetInt32().ShouldBe(3);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("{not json")]
    public void ArgumentsThatAreNotAnObject_AreRefused(string json)
    {
        Should.Throw<AssistantToolArgumentsInvalidException>(() => AssistantToolArguments.Of("squid_get_context", json, 3)).Tool.ShouldBe("squid_get_context");
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"x\":{\"a\":1,\"a\":2}}")]
    public void ADuplicateKey_IsAnInvalidArgumentsError_NotAnArgumentException(string json)
    {
        Should.Throw<AssistantToolArgumentsInvalidException>(() => AssistantToolArguments.Of("squid_call_read", json, 3));
    }
}
