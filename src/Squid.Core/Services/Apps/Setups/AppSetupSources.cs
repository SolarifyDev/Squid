using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Git;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupSources : IScopedDependency
{
    /// <summary>
    /// The package a run from <see cref="StartAppSetupCommand.SourceAddress"/> stores what it fetches in: the app's own, or for a new app the one that was named, else one named after the repository. Refuses here what
    /// storing it would refuse later, so a person hears of it at once.
    /// </summary>
    Task<string> FindPackageAsync(StartAppSetupCommand command, ActingPerson person, CancellationToken ct);
}

public sealed partial class AppSetupSources(IAppPlacementDataProvider apps, IAppPackageGuard guard, IAuthorizationService authorization) : IAppSetupSources
{
    /// <summary>How many names of left-out files a run keeps.</summary>
    public const int MaxNames = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string> FindPackageAsync(StartAppSetupCommand command, ActingPerson person, CancellationToken ct)
    {
        if (command.ProjectId is { } projectId)
        {
            var app = await apps.FindAppAsync(person.SpaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);

            return await guard.GetExclusivePackageAsync(app, ct).ConfigureAwait(false);
        }

        await authorization.EnsurePermissionAsync(new PermissionCheckRequest { UserId = person.UserId, Permission = Permission.FeedEdit, SpaceId = person.SpaceId }, ct).ConfigureAwait(false);

        var packageId = string.IsNullOrWhiteSpace(command.PackageId) ? NameOf(command.SourceAddress) : BuiltInPackageIds.Resolve(command.PackageId, null);

        await guard.EnsureIsNoAppAsync(person.SpaceId, packageId, ct).ConfigureAwait(false);

        return packageId;
    }

    /// <summary>The repository's name as a package id. Not the folder's: which part of a page address is the folder only the repository can tell.</summary>
    public static string NameOf(string sourceAddress)
    {
        if (!GitAddress.TryRead(sourceAddress, out var address))
            throw new RecipeInputInvalidException("sourceAddress", "is not the address of a repository or of a folder in it");

        var last = Uri.UnescapeDataString(address.Url.Split('/')[^1]);
        var name = last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? last[..^4] : last;
        var packageId = NotOfAnId().Replace(name, "-").Trim('-');

        if (packageId.Length is 0 or > BuiltInPackageIds.MaxLength)
            throw new RecipeInputInvalidException("packageId", "the repository's name cannot be used, give the package a name");

        return packageId;
    }

    /// <summary>What is stored with a run that was just started.</summary>
    public static string Of(string sourceAddress) => sourceAddress == null ? null : JsonSerializer.Serialize(new AppSetupSourceDto { Address = GitAddress.Clean(sourceAddress) }, Json);

    /// <summary>What is stored once it was fetched.</summary>
    public static string Of(AppSetupSourceDto source, GitLocation location, GitSnapshot snapshot) => JsonSerializer.Serialize(source with
    {
        Reference = snapshot.Revision.Reference,
        Folder = location.Folder,
        Commit = snapshot.Revision.Commit,
        LeftOut = snapshot.LeftOut.Take(MaxNames).ToList(),
        LeftOutCount = snapshot.LeftOut.Count,
        LinksLeftOut = snapshot.LinksLeftOut.Take(MaxNames).ToList(),
        LinksLeftOutCount = snapshot.LinksLeftOut.Count,
        HasSubmodules = snapshot.HasSubmodules,
        UsesLfs = snapshot.UsesLfs
    }, Json);

    public static AppSetupSourceDto Read(string stored) => stored == null ? null : JsonSerializer.Deserialize<AppSetupSourceDto>(stored, Json);

    // Every run of characters an id cannot hold, separators next to each other included.
    [GeneratedRegex("[^A-Za-z0-9]*[^A-Za-z0-9._-][^A-Za-z0-9]*|[._-]{2,}|^[._-]|[._-]$")]
    private static partial Regex NotOfAnId();
}
