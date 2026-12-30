using System;
using System.Linq;
using System.Reflection;
using Mediator.Net.Contracts;
using Squid.Core.Services.Authorization;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>
/// What every member of a space may ask about an open project without holding a role. A new message with only a permission to view projects, releases or deployments would join it unnoticed:
/// add it here when every member may see what it answers, or give it <see cref="RequiresPermissionAttribute.ThroughRoleOnly"/>.
/// </summary>
public class OpenProjectMessagesTests
{
    private static readonly string[] ForEveryMember =
    [
        "GetGitTriggerSourcesRequest", "GetMyProjectPermissionsRequest", "GetProjectGroupRequest", "GetProjectGroupsRequest", "GetProjectProgressionRequest", "GetProjectRequest", "GetProjectSummariesRequest",
        "GetProjectTriggerHistoryRequest", "GetProjectTriggerRequest", "GetProjectTriggerTypesRequest", "GetProjectTriggersRequest", "GetProjectsRequest",
        "GetReleaseDetailRequest", "GetReleaseProgressionRequest", "GetReleasesRequest", "ListProjectGroupsRequest", "ListProjectsRequest", "ListReleasesRequest"
    ];

    [Fact]
    public void MessagesEveryMemberMaySend_AreTheseAndNoOthers()
    {
        var messages = typeof(RequiresPermissionAttribute).Assembly.GetTypes().Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IMessage).IsAssignableFrom(type) && NeedsNoRole(type)).Select(type => type.Name);

        messages.Order(StringComparer.Ordinal).ShouldBe(ForEveryMember);
    }

    private static bool NeedsNoRole(Type message)
    {
        var required = message.GetCustomAttributes<RequiresPermissionAttribute>().ToList();

        return required.Count > 0 && required.All(attribute => !attribute.ThroughRoleOnly && AuthorizationService.OpenProjectPermissions.Contains(attribute.Permission));
    }
}
