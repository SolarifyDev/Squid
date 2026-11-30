using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Squid.Api.Controllers;
using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>The routes and permissions the repository page is built against.</summary>
public class BuiltInRepositoryContractTests
{
    [Theory]
    [InlineData("GET", "packages")]
    [InlineData("GET", "packages/versions")]
    [InlineData("POST", "packages/version/delete")]
    [InlineData("GET", "retention")]
    [InlineData("POST", "retention")]
    [InlineData("GET", "retention/preview")]
    [InlineData("GET", "summary")]
    public void TheController_ExposesTheRoute(string method, string template)
    {
        var routes = typeof(BuiltInPackageController).GetMethods().SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()).Where(a => a.Template == template).SelectMany(a => a.HttpMethods);

        routes.ShouldContain(method);
    }

    [Fact]
    public void TheControllerRoute_IsTheExistingBuiltInFeedPrefix()
    {
        typeof(BuiltInPackageController).GetCustomAttribute<RouteAttribute>().Template.ShouldBe("api/builtin-feed");
    }

    [Theory]
    [InlineData(typeof(DeleteBuiltInPackageVersionCommand), Permission.FeedEdit)]
    [InlineData(typeof(SetBuiltInRepositoryRetentionCommand), Permission.FeedEdit)]
    [InlineData(typeof(GetBuiltInRepositoryRetentionRequest), Permission.FeedView)]
    [InlineData(typeof(PreviewBuiltInRepositoryRetentionRequest), Permission.FeedView)]
    [InlineData(typeof(GetBuiltInRepositorySummaryRequest), Permission.FeedView)]
    public void TheMessage_RequiresTheRightPermission(Type message, Permission expected)
    {
        message.GetCustomAttributes<RequiresPermissionAttribute>().Single().Permission.ShouldBe(expected);
    }

    [Fact]
    public void TheEnforceCommand_CarriesNoPermissionOrSpace_BecauseOnlyTheJobSendsIt()
    {
        typeof(EnforceBuiltInPackageRetentionCommand).GetCustomAttributes<RequiresPermissionAttribute>().ShouldBeEmpty();
        typeof(Squid.Message.Contracts.ISpaceScoped).IsAssignableFrom(typeof(EnforceBuiltInPackageRetentionCommand)).ShouldBeFalse();
    }
}
