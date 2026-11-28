using Shouldly;
using Squid.Message.Requests.Deployments.LifeCycle;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Xunit;

namespace Squid.UnitTests.Requests;

public class PaginationContractTests
{
    [Fact]
    public void GetProjectsRequest_DefaultPageAvoidsEmptyFirstPage()
    {
        var request = new GetProjectsRequest();

        request.PageIndex.ShouldBe(1);
        request.PageSize.ShouldBe(20);
    }

    [Fact]
    public void GetProjectGroupsRequest_DefaultPageAvoidsEmptyFirstPage()
    {
        var request = new GetProjectGroupsRequest();

        request.PageIndex.ShouldBe(1);
        request.PageSize.ShouldBe(20);
    }

    [Fact]
    public void GetLifecycleRequest_DefaultPageAvoidsEmptyFirstPage()
    {
        var request = new GetLifecycleRequest();

        request.PageIndex.ShouldBe(1);
        request.PageSize.ShouldBe(20);
    }
}
