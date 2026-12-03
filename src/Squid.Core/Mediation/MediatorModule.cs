using Squid.Core.Middlewares.Authorization;
using Squid.Core.Middlewares.Idempotency;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Middlewares.UnifyResponse;
using Squid.Core.Middlewares.UnitOfWork;

namespace Squid.Core.Mediation;

public class MediatorModule : Module
{
    private readonly Assembly[] _assemblies;

    public MediatorModule(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        _assemblies = assemblies;
    }

    protected override void Load(ContainerBuilder builder)
    {
        var mediatorBuilder = new MediatorBuilder();

        mediatorBuilder.RegisterHandlers(_assemblies);
        mediatorBuilder.ConfigureGlobalReceivePipe(c =>
        {
            c.UseLogger();
            c.UseSpaceScope();
            c.UseAuthorization();
            c.UseUnitOfWork();
            c.UseUnifyResponse();
            c.UseMessageValidator();
            // Anything that may refuse a call (the AI-agent gate) goes here, before idempotency: a refused call must not reserve its key.
            c.UseIdempotency();
        });

        builder.RegisterMediator(mediatorBuilder);
        
        builder.RegisterAssemblyTypes(_assemblies)
            .Where(t => t.IsClass && typeof(IFluentMessageValidator).IsAssignableFrom(t))
            .AsSelf().AsImplementedInterfaces();
    }
}