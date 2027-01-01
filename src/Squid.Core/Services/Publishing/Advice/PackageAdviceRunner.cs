using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Packages.Reading;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Publishing.Advice.Failures;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

internal interface IPackageAdviceRunner : IScopedDependency
{
    /// <summary>Takes the question and asks the model. Does nothing for one that is over, or that another server has.</summary>
    Task AnswerAsync(int adviceId, CancellationToken ct);
}

internal sealed class PackageAdviceRunner(IPackageAdviceStore store, IPackageAdviceDataProvider data, IPackageAdviceGate gate, IPackageTextReader reader, PackageAdviceSetting setting, PackageReadingSetting reading, IFailedPublishDataProvider failures, IFailureTextReader texts) : IPackageAdviceRunner
{
    private static readonly string Owner = $"{System.Environment.MachineName}/{System.Environment.ProcessId}";

    public async Task AnswerAsync(int adviceId, CancellationToken ct)
    {
        if (await store.ClaimAsync(adviceId, Owner, setting, ct).ConfigureAwait(false) is not { } claim) return;

        await using var hold = new AppSetupHold(token => store.RenewAsync(adviceId, claim, setting.Lease, token), setting.Lease, setting.RenewEvery, ct);

        try
        {
            var answer = await AskAsync(adviceId, claim, hold.Token).ConfigureAwait(false);

            await KeepAsync(adviceId, claim, answer).ConfigureAwait(false);
        }
        catch (AdviceFailedException ex) when (!hold.Token.IsCancellationRequested)
        {
            Log.Information(ex, "Package advice: question {AdviceId} ended without an answer ({Code})", adviceId, ex.Code);

            await store.FailAsync(adviceId, claim, ex.Code, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!hold.Token.IsCancellationRequested && !MayPass(ex))
        {
            Log.Error(ex, "Package advice: question {AdviceId} failed in a way that asking again does not help", adviceId);

            await store.FailAsync(adviceId, claim, PackageAdviceResultCodes.Stopped, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await LetGoAsync(adviceId, claim, hold, ex, ct).ConfigureAwait(false);
        }
    }

    // From the beginning, also after another server had begun: what was said so far is kept nowhere, since it holds the text of files.
    private async Task<AdviceAnswer> AskAsync(int adviceId, int claim, CancellationToken ct)
    {
        var advice = await data.FindAsync(adviceId, ct).ConfigureAwait(false);
        var calls = new Calls(store, gate, setting, advice, claim);
        var talk = advice.ServerTaskId is { } taskId ? await AboutFailureAsync(advice, taskId, calls, ct).ConfigureAwait(false) : await AboutPackageAsync(advice, calls, ct).ConfigureAwait(false);

        return await talk.AskAsync(ct).ConfigureAwait(false);
    }

    // Made again the same way it was made for the person, and held against what they agreed to: a variable or the log may be another one since, and what would be sent then nobody has read.
    private async Task<AdviceTalk> AboutFailureAsync(PackageAdvice advice, int taskId, IAdviceCalls calls, CancellationToken ct)
    {
        var failed = await failures.FindAsync(advice.SpaceId, advice.ProjectId.GetValueOrDefault(), taskId, ct).ConfigureAwait(false) ?? throw new AdviceFailedException(PackageAdviceResultCodes.TextChanged);
        var text = await ReadTextAsync(failed, ct).ConfigureAwait(false);

        return text?.Sha256 == advice.TextSha256 ? new FailureConversation(text, setting, calls) : throw new AdviceFailedException(PackageAdviceResultCodes.TextChanged);
    }

    private async Task<FailureText> ReadTextAsync(FailedPublish failed, CancellationToken ct)
    {
        try
        {
            return await texts.ReadAsync(failed, ct).ConfigureAwait(false);
        }
        catch (FailureOutputUnreadableException)
        {
            return null;
        }
    }

    private async Task<AdviceTalk> AboutPackageAsync(PackageAdvice advice, IAdviceCalls calls, CancellationToken ct)
    {
        var package = await data.FindPackageAsync(advice.BuiltinPackageId, ct).ConfigureAwait(false) ?? throw new AdviceFailedException(PackageAdviceResultCodes.PackageUnreadable);
        var question = new AdviceQuestion(package.FeedId, package.PackageId, package.Version, advice.PackageSha256, PackageFactsJson.Deserialize(package.Facts) ?? new PackageFacts());

        return new AdviceConversation(reader, setting, reading, question, calls);
    }

    // The model was paid for its answer, so whatever happens here it is not asked again. That is also why a server that stops does not break this off; one that lost the question changes nothing, since the store asks whose it is.
    private async Task KeepAsync(int adviceId, int claim, AdviceAnswer answer)
    {
        for (var time = 1; ; time++)
        {
            try
            {
                await store.CompleteAsync(adviceId, claim, answer, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (time < setting.MaxTimesStored && MayPass(ex))
            {
                Log.Warning(ex, "Package advice: the answer to question {AdviceId} could not be stored and is stored again", adviceId);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Package advice: the answer to question {AdviceId} could not be stored and is lost", adviceId);

                await store.FailAsync(adviceId, claim, PackageAdviceResultCodes.Stopped, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await Task.Delay(setting.StoreAgainAfter, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool MayPass(Exception ex) => PostgresTransientFailureClassifier.IsTransient(ex) || ex is IOException or HttpRequestException;

    private async Task LetGoAsync(int adviceId, int claim, AppSetupHold hold, Exception ex, CancellationToken ct)
    {
        if (hold.IsLost)
        {
            Log.Information("Package advice: question {AdviceId} is no longer held by this server (cancelled or taken over)", adviceId);
            return;
        }

        var isStopping = ct.IsCancellationRequested;

        if (!isStopping) Log.Error(ex, "Package advice: question {AdviceId} failed on this server and is tried again", adviceId);

        await store.ReleaseAsync(adviceId, claim, !isStopping).ConfigureAwait(false);
    }

    private sealed class Calls(IPackageAdviceStore store, IPackageAdviceGate gate, PackageAdviceSetting setting, PackageAdvice advice, int claim) : IAdviceCalls
    {
        // The row last: of a cancellation and a call that meet, the call sees it.
        public async Task<AdviceModel> AllowAsync(CancellationToken ct)
        {
            var model = await gate.EnsureAsync(advice, ct).ConfigureAwait(false);

            return await store.RenewAsync(advice.Id, claim, setting.Lease, ct).ConfigureAwait(false) ? model : throw new AdviceFailedException(PackageAdviceResultCodes.Cancelled);
        }

        // Also when the question ended meanwhile: it was spent.
        public Task SpentAsync(ModelUsage usage, CancellationToken ct) => store.AddSpentAsync(advice.Id, claim, usage, CancellationToken.None);
    }
}
