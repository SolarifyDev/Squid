using Squid.Core.Services.Security.Rewrap;

namespace Squid.Core.Jobs.RecurringJobs;

/// <summary>
/// Background job that gradually rewraps V1/V2 or retired-key at-rest secrets to the active V3 format and key ID.
/// Uses <see cref="Lazy{T}"/> so startup job discovery never builds the encryption service when MasterKey is unconfigured.
/// </summary>
public class AtRestRewrapRecurringJob(Lazy<IAtRestRewrapService> rewrapService) : IRecurringJob
{
    public string JobId => "at-rest-secret-rewrap";

    public string CronExpression => "*/5 * * * *";

    public Task Execute() => rewrapService.Value.ExecuteAsync();
}
