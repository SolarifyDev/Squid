using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>Reads a Dockerfile somebody gave an app, and says what keeps it from being taken. It makes nothing safe: a command in it can do what one in any project's own Dockerfile can.</summary>
public interface IAppDockerfileCheck : IScopedDependency
{
    AppDockerfile Check(string text);
}
