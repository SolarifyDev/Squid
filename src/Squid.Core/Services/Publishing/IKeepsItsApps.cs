using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>A recipe whose apps stay with it until another is named, also when a new version fits another one better.</summary>
public interface IKeepsItsApps
{
    /// <summary>Whether it can still make the app from this version. When it cannot and the project brings its own Dockerfile, that one is used.</summary>
    bool CanMake(PackageFacts facts);
}
