using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Requests;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Runners;

/// <inheritdoc cref="IAssistantRunnerService"/>
public sealed class AssistantRunnerService(IAssistantRunnerStore store, IAssistantModelStatusReader status, IAssistantRunnerPairingLimiter limiter, ICurrentUser currentUser, ICallerOriginAccessor origin, IRepository repository) : IAssistantRunnerService
{
    public const string DefaultName = "My computer";

    public async Task<AssistantRunnerPairingDto> CreatePairingAsync(CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(CreatePairingAsync));

        await EnsureLocalEnginesAllowedAsync(ct).ConfigureAwait(false);
        await EnsureRoomForAnotherComputerAsync(userId, ct).ConfigureAwait(false);

        var code = AssistantRunnerCredentials.NewPairingCode();
        var expires = await store.SavePairingAsync(userId, AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(code)), ct).ConfigureAwait(false);

        return new AssistantRunnerPairingDto { Code = code, ExpiresAt = expires };
    }

    public async Task<PagedResult<AssistantRunnerDto>> ListAsync(ListAssistantRunnersRequest request, CancellationToken ct)
    {
        var page = await store.ListAsync(EnsureUser(), request.Skip, Math.Clamp(request.Take, 1, PagedRequest.MaxTake), ct).ConfigureAwait(false);

        return new PagedResult<AssistantRunnerDto> { Items = page.Items.Select(AssistantRunnerMapping.ToDto).ToList(), TotalCount = page.TotalCount };
    }

    public async Task RevokeAsync(DeleteAssistantRunnerCommand command, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(RevokeAsync));

        if (!await store.RevokeAsync(command.RunnerId, userId, ct).ConfigureAwait(false))
            throw new RunnerNotFoundException(command.RunnerId);
    }

    public async Task<AssistantRunnerPairedDto> PairAsync(PairAssistantRunnerBody body, string address, CancellationToken ct)
    {
        limiter.EnsureAllowed(address);

        await EnsureLocalEnginesAllowedAsync(ct).ConfigureAwait(false);

        var token = AssistantRunnerCredentials.NewRunnerToken();
        var code = AssistantRunnerCredentials.NormalizeCode(body?.Code);
        var runner = code == null ? null : await store.RedeemPairingAsync(AssistantRunnerCredentials.Hash(code), Guid.NewGuid(), NameOf(body.Name), ShortOrEmpty(body.Platform), ShortOrEmpty(body.Version), AssistantRunnerCredentials.Hash(token), ct).ConfigureAwait(false);

        if (runner == null)
        {
            limiter.RecordFailure(address);

            throw new RunnerPairingInvalidException();
        }

        return new AssistantRunnerPairedDto { Id = runner.Id, Token = token };
    }

    public async Task<AssistantRunnerIdentity> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (!AssistantRunnerCredentials.LooksLikeRunnerToken(token))
            throw new RunnerTokenInvalidException();

        var runner = await store.FindByTokenHashAsync(AssistantRunnerCredentials.Hash(token), ct).ConfigureAwait(false);

        if (runner == null || !AssistantRunnerCredentials.HashMatches(runner.TokenHash, token))
            throw new RunnerTokenInvalidException();

        if (runner.Revoked)
            throw new RunnerRevokedException();

        await store.TouchAsync(runner.Id, ct).ConfigureAwait(false);

        return new AssistantRunnerIdentity(runner.Id, runner.UserId, runner.Name);
    }

    public async Task<RunnerPresenceDto> UpdatePresenceAsync(AssistantRunnerIdentity runner, RunnerPresenceBody body, CancellationToken ct)
    {
        var harnesses = AssistantRunnerHarnesses.Clean(body?.Harnesses);

        if (!await store.UpdatePresenceAsync(runner.RunnerId, NameOf(body?.Name ?? runner.Name), ShortOrEmpty(body?.Platform), ShortOrEmpty(body?.Version), AssistantRunnerHarnesses.Serialize(harnesses), ct).ConfigureAwait(false))
            throw new RunnerRevokedException();

        return new RunnerPresenceDto { Id = runner.RunnerId, Owner = await OwnerNameAsync(runner.UserId, ct).ConfigureAwait(false) };
    }

    private async Task<string> OwnerNameAsync(int userId, CancellationToken ct)
    {
        var user = await repository.QueryNoTracking<UserAccount>(u => u.Id == userId).Select(u => new { u.DisplayName, u.UserName }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return string.IsNullOrWhiteSpace(user?.DisplayName) ? user?.UserName : user.DisplayName;
    }

    private async Task EnsureRoomForAnotherComputerAsync(int userId, CancellationToken ct)
    {
        if (await store.CountActiveAsync(userId, ct).ConfigureAwait(false) >= AssistantRunnerLimits.MaxRunnersPerUser)
            throw new RunnerLimitReachedException(AssistantRunnerLimits.MaxRunnersPerUser);
    }

    private async Task EnsureLocalEnginesAllowedAsync(CancellationToken ct)
    {
        if (!(await status.GetAsync(ct).ConfigureAwait(false)).AllowLocalEngines)
            throw new AssistantLocalEnginesDisabledException();
    }

    private static string NameOf(string name) => string.IsNullOrWhiteSpace(AssistantRunnerHarnesses.Short(name)) ? DefaultName : AssistantRunnerHarnesses.Short(name);

    private static string ShortOrEmpty(string text) => AssistantRunnerHarnesses.Short(text) ?? string.Empty;

    private int EnsureInteractiveUser(string operation)
    {
        if (!origin.IsInteractiveSession)
            throw new InteractiveSessionRequiredException(operation);

        return EnsureUser();
    }

    private int EnsureUser() => currentUser.Id ?? throw new InteractiveSessionRequiredException("assistant");
}

public static class AssistantRunnerMapping
{
    public static AssistantRunnerDto ToDto(AssistantRunnerRecord runner) => new()
    {
        Id = runner.Id,
        Name = runner.Name,
        Platform = runner.Platform,
        Version = runner.Version,
        Online = runner.Online,
        LastSeenDate = runner.LastSeenDate,
        CreatedDate = runner.CreatedDate,
        Harnesses = AssistantRunnerHarnesses.Parse(runner.HarnessesJson)
    };
}
