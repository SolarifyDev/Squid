using System.Linq;
using System.Reflection;
using Autofac;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>Seam test: the registry the container builds (through the assembly scan <c>SquidModule</c> runs) holds every descriptor once.</summary>
public class ActionTypeDescriptorWiringTests
{
    [Fact]
    public void Container_ResolvesTheRegistry_WithEveryActionTypeConstant()
    {
        var builder = new ContainerBuilder();
        var module = new SquidModule(Serilog.Core.Logger.None, new ConfigurationBuilder().Build());

        typeof(SquidModule).GetMethod("RegisterDependency", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(module, new object[] { builder });

        using var container = builder.Build();

        var registry = container.Resolve<IActionTypeDescriptorRegistry>();

        registry.All.Select(s => s.Type).OrderBy(t => t).ShouldBe(SpecialVariables.ActionTypes.All.OrderBy(t => t));
        container.Resolve<IActionTypeDescriptorRegistry>().ShouldBeSameAs(registry);
    }
}
