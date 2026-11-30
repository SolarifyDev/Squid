using FluentValidation;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.FluentMessageValidator;
using Squid.Core.Validators;
using Squid.Message.Requests;

namespace Squid.UnitTests.Validators;

public class PagedRequestValidatorTests
{
    [Theory]
    [InlineData(0, PagedRequest.DefaultTake, true)]
    [InlineData(0, 1, true)]
    [InlineData(100, PagedRequest.MaxTake, true)]
    [InlineData(-1, 10, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, PagedRequest.MaxTake + 1, false)]
    public void Paging_IsValidatedOnEveryDerivedRequest(int skip, int take, bool valid)
    {
        var specification = new MessageValidatorSpecification<IReceiveContext<IMessage>>([new PagedRequestValidator()]);
        var context = new Mock<IReceiveContext<IMessage>>();

        context.Setup(c => c.Message).Returns(new SampleListRequest { Skip = skip, Take = take });

        var act = () => specification.Execute(context.Object, CancellationToken.None);

        if (valid) act.ShouldNotThrow();
        else act.ShouldThrow<ValidationException>();
    }

    [Fact]
    public void Defaults_AreTheDocumentedPage()
    {
        var request = new SampleListRequest();

        request.Skip.ShouldBe(0);
        request.Take.ShouldBe(30);
        PagedRequest.MaxTake.ShouldBe(500);
    }

    public class SampleListRequest : PagedRequest, IRequest
    {
    }
}
