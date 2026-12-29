using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Releases.Exceptions;

public abstract class CreateReleaseAssertionException : InvalidOperationException
{
    protected CreateReleaseAssertionException(string message) : base(message)
    {
    }
}

public sealed class ReleaseProjectNotFoundException : CreateReleaseAssertionException
{
    public int ProjectId { get; }

    public ReleaseProjectNotFoundException(int projectId)
        : base($"Project {projectId} not found")
    {
        ProjectId = projectId;
    }
}

public sealed class ReleaseChannelNotFoundException : CreateReleaseAssertionException
{
    public int ChannelId { get; }

    public ReleaseChannelNotFoundException(int channelId)
        : base($"Channel {channelId} not found")
    {
        ChannelId = channelId;
    }
}

public sealed class ReleaseChannelProjectMismatchException : CreateReleaseAssertionException
{
    public int ChannelId { get; }

    public int ExpectedProjectId { get; }

    public int ActualProjectId { get; }

    public ReleaseChannelProjectMismatchException(int channelId, int expectedProjectId, int actualProjectId)
        : base($"Channel {channelId} does not belong to project {expectedProjectId}")
    {
        ChannelId = channelId;
        ExpectedProjectId = expectedProjectId;
        ActualProjectId = actualProjectId;
    }
}

public sealed class ReleaseSpaceMismatchException : CreateReleaseAssertionException
{
    public int ProjectId { get; }

    public int ChannelId { get; }

    public int ProjectSpaceId { get; }

    public int ChannelSpaceId { get; }

    public ReleaseSpaceMismatchException(int projectId, int channelId, int projectSpaceId, int channelSpaceId)
        : base($"Project {projectId} and channel {channelId} space mismatch")
    {
        ProjectId = projectId;
        ChannelId = channelId;
        ProjectSpaceId = projectSpaceId;
        ChannelSpaceId = channelSpaceId;
    }
}

public sealed class ChannelRulesCannotBeIgnoredException : CreateReleaseAssertionException
{
    public int ProjectId { get; }

    public ChannelRulesCannotBeIgnoredException(int projectId)
        : base($"Project {projectId} does not allow ignoring channel rules")
    {
        ProjectId = projectId;
    }
}

/// <summary>A step builds the app, and which file it builds cannot be told now, so nobody can look for private values in it.</summary>
public sealed class ReleaseBuiltVersionUnknownException(string actionName) : CreateReleaseAssertionException($"The step '{actionName}' builds the app, and Squid first looks for private values in the version it builds. Choose a version that is uploaded to Squid, not a variable or a package of another feed");

public sealed class ReleaseDuplicateVersionException : CreateReleaseAssertionException, IResourceConflictException
{
    public int ProjectId { get; }

    public int ChannelId { get; }

    public string Version { get; }

    /// <summary>The release that holds the version, when the check found it (not when only the unique index refused a racing insert).</summary>
    public int? ExistingReleaseId { get; }

    public ReleaseDuplicateVersionException(int projectId, int channelId, string version, int? existingReleaseId = null)
        : base($"Release version '{version}' already exists for project {projectId} in channel {channelId}")
    {
        ProjectId = projectId;
        ChannelId = channelId;
        Version = version;
        ExistingReleaseId = existingReleaseId;
    }
}

public sealed class ReleaseDefaultChannelNotFoundException : CreateReleaseAssertionException
{
    public int ProjectId { get; }

    public ReleaseDefaultChannelNotFoundException(int projectId)
        : base($"Project {projectId} has no default channel; pass channelId")
    {
        ProjectId = projectId;
    }
}

public sealed class ReleaseVersionRequiredException : CreateReleaseAssertionException
{
    public int ProjectId { get; }

    public int ChannelId { get; }

    public ReleaseVersionRequiredException(int projectId, int channelId, string reason)
        : base($"A version is required for the release of project {projectId} in channel {channelId}: {reason}")
    {
        ProjectId = projectId;
        ChannelId = channelId;
    }
}

/// <summary>A release asked for without a version for some of its package steps, where Squid found none: each problem names the step and why.</summary>
public sealed class ReleasePackageVersionsUnresolvedException : CreateReleaseAssertionException
{
    public IReadOnlyList<string> Problems { get; }

    public ReleasePackageVersionsUnresolvedException(IReadOnlyList<string> problems)
        : base($"No package version could be chosen: {string.Join("; ", problems)}. Select a version for each in selectedPackages")
    {
        Problems = problems;
    }
}
