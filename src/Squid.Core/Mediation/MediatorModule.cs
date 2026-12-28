using Squid.Core.Middlewares.AgentGate;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Middlewares.Idempotency;
using Squid.Core.Middlewares.PersonReveal;
using Squid.Core.Middlewares.ProcessContext;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Middlewares.TargetEnrollment;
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
            c.UseProcessContextValidation();
            c.UseTargetEnrollment();
            // Anything that may refuse a call goes before idempotency: a refused call must not reserve its key.
            c.UseAgentGate();
            c.UseIdempotency();
            // Inside idempotency: its record holds the link to a value kept for a person, never the value; the change and its reveal slot are one transaction.
            c.UsePersonReveal();
            c.UseDryRun();
        });

        builder.RegisterMediator(mediatorBuilder);
        
        builder.RegisterAssemblyTypes(_assemblies)
            .Where(t => t.IsClass && typeof(IFluentMessageValidator).IsAssignableFrom(t))
            .AsSelf().AsImplementedInterfaces();
    }
}